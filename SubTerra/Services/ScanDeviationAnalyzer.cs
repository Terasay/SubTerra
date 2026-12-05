using System.IO;
using System.Numerics;
using SubTerra.Models;

namespace SubTerra.Services;

internal readonly record struct DeviationPoint(Vector3 Position, double? DistanceMeters);
internal sealed record DirectedScanComparison(DeviationPoint[] Points, int WithinTolerance, int AboveTolerance, double? RmsMeters)
{
    public int NoNeighbor => Points.Length - WithinTolerance - AboveTolerance;
}
internal sealed record ScanComparison(DirectedScanComparison ToReference, DirectedScanComparison ToActive);
internal sealed record PlaneDeviation(DeviationPoint[] Points, int PointCount, double Minimum, double Maximum,
    double RmsMeters, double Coverage, Vector3 PositiveDirection);

internal static class ScanDeviationAnalyzer
{
    public const int MapPointLimit = 120_000;
    private const int CoverageSize = 64;

    public static bool ValidDistances(double tolerance, double searchRadius) => double.IsFinite(tolerance) &&
        double.IsFinite(searchRadius) && tolerance > 0 && searchRadius > tolerance && searchRadius <= 100;

    public static ScanComparison Compare(ScanObject active, ScanObject reference, double tolerance, double searchRadius,
        IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (active.Id == reference.Id || !active.IsVisible || !reference.IsVisible || active.PointCount == 0 || reference.PointCount == 0)
            throw new InvalidDataException("Выберите два видимых скана с точками.");
        if (!ValidDistances(tolerance, searchRadius))
            throw new InvalidDataException("Радиус поиска должен превышать допуск и быть не больше 100 м.");

        var activePoints = Sample(active, token);
        var referencePoints = Sample(reference, token);
        progress?.Report(20);
        var toReference = CompareDirection(activePoints, referencePoints, tolerance, searchRadius, progress, 20, token);
        var toActive = CompareDirection(referencePoints, activePoints, tolerance, searchRadius, progress, 60, token);
        progress?.Report(100);
        return new(toReference, toActive);
    }

    private static Vector3[] Sample(ScanObject scan, CancellationToken token)
    {
        var total = scan.PointCount;
        var result = new Vector3[Math.Min(total, MapPointLimit)];
        var matrix = scan.Matrix;
        var random = new Random(42);
        int GetOrdinal(int index)
        {
            var from = (int)((long)index * total / result.Length);
            var end = (int)((long)(index + 1) * total / result.Length);
            return end - from == 1 ? from : random.Next(from, end);
        }

        var ordinal = 0;
        var output = 0;
        var next = GetOrdinal(0);
        for (var i = 0; i < scan.Source.Points.Length; i++)
        {
            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
            if (!scan.Includes(i) || ordinal++ != next) continue;
            result[output++] = Vector3.Transform(scan.Source.Points[i].Position, matrix);
            if (output == result.Length) break;
            next = GetOrdinal(output);
        }
        return result;
    }

    private static DirectedScanComparison CompareDirection(Vector3[] points, Vector3[] reference, double tolerance, double radius,
        IProgress<double>? progress, int startProgress, CancellationToken token)
    {
        var neighbors = new NeighborIndex(reference, token);
        var limitSquared = radius * radius;
        var toleranceSquared = tolerance * tolerance;
        var within = 0;
        var outside = 0;
        double sumSquares = 0;
        var result = new DeviationPoint[points.Length];
        for (var i = 0; i < points.Length; i++)
        {
            if ((i & 1023) == 0)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(startProgress + 40d * i / points.Length);
            }
            var square = neighbors.NearestSquared(points[i], limitSquared);
            if (square is { } distance)
            {
                if (distance <= toleranceSquared) within++;
                else outside++;
                sumSquares += distance;
            }
            result[i] = new(points[i], square is { } value ? Math.Sqrt(value) : null);
        }
        token.ThrowIfCancellationRequested();
        return new(result, within, outside, within + outside > 0 ? Math.Sqrt(sumSquares / (within + outside)) : null);
    }

    public static bool ValidPlaneBand(double bandMeters) => double.IsFinite(bandMeters) && bandMeters is > 0 and <= 100;

    public static PlaneDeviation MapPlane(ScanObject scan, StructureSurface plane, double band, IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!ValidPlaneBand(band) || !scan.IsVisible || scan.PointCount == 0 || plane.Boundary.Length < 3 ||
            plane.Review != StructureReviewState.Confirmed || plane.IsDraftSupport)
            throw new InvalidDataException("Выберите видимый скан, подтверждённую поверхность и допустимую полосу отклонений.");

        var normalLength = plane.Normal.Length();
        if (!float.IsFinite(normalLength) || normalLength <= 1e-8f || !double.IsFinite(plane.Offset))
            throw new InvalidDataException("Некорректная опорная плоскость.");
        var normal = plane.Normal / normalLength;
        var offset = plane.Offset / normalLength;
        var absolute = Vector3.Abs(normal);
        var dominant = absolute.Z >= Math.Max(absolute.X, absolute.Y) ? normal.Z : absolute.X >= absolute.Y ? normal.X : normal.Y;
        if (dominant < 0) { normal = -normal; offset = -offset; }
        var origin = plane.Boundary[0];
        var u = Vector3.Normalize(Vector3.Cross(normal, absolute.Z > .9f ? Vector3.UnitY : Vector3.UnitZ));
        var v = Vector3.Cross(normal, u);
        Vector2 Project(Vector3 point) => new(Vector3.Dot(point - origin, u), Vector3.Dot(point - origin, v));

        var boundary = plane.Boundary.Select(Project).ToArray();
        var edges = boundary.Select((point, index) =>
        {
            var start = boundary[(index + boundary.Length - 1) % boundary.Length];
            var direction = point - start;
            return (Start: start, Direction: direction, Tolerance: 1e-6 * direction.Length());
        }).ToArray();
        var minimum = boundary.Aggregate(Vector2.Min);
        var maximum = boundary.Aggregate(Vector2.Max);
        var size = maximum - minimum;
        if (!(size.X > 0 && size.Y > 0)) throw new InvalidDataException("Границы опорной поверхности вырождены.");
        var cells = new bool[CoverageSize, CoverageSize];
        var matrix = scan.Matrix;
        var points = new List<DeviationPoint>(Math.Min(scan.PointCount, MapPointLimit));
        var random = new Random(42);
        var count = 0;
        var low = double.PositiveInfinity;
        var high = double.NegativeInfinity;
        double sumSquares = 0;
        for (var i = 0; i < scan.Source.Points.Length; i++)
        {
            if ((i & 4095) == 0)
            {
                token.ThrowIfCancellationRequested();
                progress?.Report(95d * i / scan.Source.Points.Length);
            }
            if (!scan.Includes(i)) continue;
            var position = Vector3.Transform(scan.Source.Points[i].Position, matrix);
            var distance = PlanePatch.Distance(normal, offset, position);
            if (Math.Abs(distance) > band) continue;
            var projected = Project(position);
            if (projected.X < minimum.X || projected.X > maximum.X || projected.Y < minimum.Y || projected.Y > maximum.Y ||
                !Inside(edges, projected)) continue;

            count++;
            low = Math.Min(low, distance);
            high = Math.Max(high, distance);
            sumSquares += distance * distance;
            var relative = (projected - minimum) / size;
            cells[Math.Clamp((int)(relative.X * CoverageSize), 0, CoverageSize - 1),
                Math.Clamp((int)(relative.Y * CoverageSize), 0, CoverageSize - 1)] = true;
            if (points.Count < MapPointLimit) points.Add(new(position, distance));
            else
            {
                var slot = random.Next(count);
                if (slot < MapPointLimit) points[slot] = new(position, distance);
            }
        }
        token.ThrowIfCancellationRequested();
        if (count == 0) throw new InvalidDataException("В пределах поверхности и заданной полосы нет точек активного скана.");

        int inside = 0, occupied = 0;
        for (var x = 0; x < CoverageSize; x++)
            for (var y = 0; y < CoverageSize; y++)
            {
                var center = minimum + size * new Vector2((x + .5f) / CoverageSize, (y + .5f) / CoverageSize);
                if (!Inside(edges, center)) continue;
                inside++;
                if (cells[x, y]) occupied++;
            }
        progress?.Report(100);
        return new(points.ToArray(), count, low, high, Math.Sqrt(sumSquares / count), inside > 0 ? (double)occupied / inside : 0, normal);
    }

    private static bool Inside((Vector2 Start, Vector2 Direction, double Tolerance)[] edges, Vector2 point)
    {
        var positive = false;
        var negative = false;
        foreach (var (start, direction, tolerance) in edges)
        {
            var delta = point - start;
            var cross = direction.X * (double)delta.Y - direction.Y * (double)delta.X;
            positive |= cross > tolerance;
            negative |= cross < -tolerance;
            if (positive && negative) return false;
        }
        return true;
    }

    private sealed class NeighborIndex
    {
        private static readonly IComparer<Vector3>[] Comparers = Enumerable.Range(0, 3)
            .Select(axis => Comparer<Vector3>.Create((a, b) => a[axis].CompareTo(b[axis]))).ToArray();
        private readonly Vector3[] _points;
        private readonly (Vector3 Min, Vector3 Max, int Axis)[] _bounds;

        public NeighborIndex(Vector3[] points, CancellationToken token)
        {
            _points = (Vector3[])points.Clone();
            _bounds = new (Vector3, Vector3, int)[points.Length];
            Build(0, points.Length, token);
        }

        private void Build(int start, int end, CancellationToken token)
        {
            if (start == end) return;
            token.ThrowIfCancellationRequested();
            var min = _points[start];
            var max = min;
            for (var i = start + 1; i < end; i++)
            {
                min = Vector3.Min(min, _points[i]);
                max = Vector3.Max(max, _points[i]);
            }
            var size = max - min;
            var axis = size.X >= Math.Max(size.Y, size.Z) ? 0 : size.Y >= size.Z ? 1 : 2;
            var middle = start + (end - start) / 2;
            _bounds[middle] = (min, max, axis);
            if (end - start == 1) return;
            Array.Sort(_points, start, end - start, Comparers[axis]);
            Build(start, middle, token);
            Build(middle + 1, end, token);
        }

        public double? NearestSquared(Vector3 point, double limit)
        {
            var best = Math.BitIncrement(limit);
            Search(0, _points.Length, point, ref best);
            return best <= limit ? best : null;
        }

        private void Search(int start, int end, Vector3 point, ref double best)
        {
            if (start == end) return;
            var middle = start + (end - start) / 2;
            var (min, max, axis) = _bounds[middle];
            if (DistanceSquared(point, Vector3.Clamp(point, min, max)) >= best) return;
            var candidate = _points[middle];
            best = Math.Min(best, DistanceSquared(point, candidate));
            if (point[axis] < candidate[axis])
            {
                Search(start, middle, point, ref best);
                Search(middle + 1, end, point, ref best);
            }
            else
            {
                Search(middle + 1, end, point, ref best);
                Search(start, middle, point, ref best);
            }
        }

        private static double DistanceSquared(Vector3 a, Vector3 b)
        {
            var x = (double)a.X - b.X;
            var y = (double)a.Y - b.Y;
            var z = (double)a.Z - b.Z;
            return x * x + y * y + z * z;
        }
    }
}
