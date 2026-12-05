using System.Numerics;

namespace SubTerra.Services;

internal static class RoomContour
{
    private const double EdgeTolerance = 1e-6;

    public static double SignedArea(Vector3[] vertices)
    {
        var origin = XY(vertices[0]);
        double area = 0;
        for (var i = 1; i < vertices.Length - 1; i++) area += Cross(origin, XY(vertices[i]), XY(vertices[i + 1]));
        return area / 2;
    }

    public static bool IsConcave(Vector3[] vertices)
    {
        for (var i = 0; i < vertices.Length; i++)
        {
            var a = XY(vertices[i]);
            var b = XY(vertices[(i + 1) % vertices.Length]);
            var c = XY(vertices[(i + 2) % vertices.Length]);
            if (Cross(a, b, c) < -EdgeTolerance * Math.Max(Vector2.Distance(a, b), Vector2.Distance(b, c))) return true;
        }
        return false;
    }

    public static bool IsSimple(Vector3[] vertices, bool allowStraightCorners)
    {
        if (vertices.Length < 3 || !(SignedArea(vertices) > 0)) return false;
        for (var i = 0; i < vertices.Length; i++)
        {
            var next = (i + 1) % vertices.Length;
            var a = XY(vertices[i]);
            var b = XY(vertices[next]);
            var c = XY(vertices[(next + 1) % vertices.Length]);
            var length = Vector2.Distance(a, b);
            if (length < .01) return false;
            var cross = Cross(a, b, c);
            var tolerance = allowStraightCorners ? EdgeTolerance * Math.Max(length, Vector2.Distance(b, c)) : 1e-7;
            if (Math.Abs(cross) <= tolerance && (!allowStraightCorners || Vector2.Dot(b - a, c - b) <= 0)) return false;

            for (var j = i + 2; j < vertices.Length; j++)
            {
                var afterJ = (j + 1) % vertices.Length;
                if (afterJ != i && Intersect(a, b, XY(vertices[j]), XY(vertices[afterJ]))) return false;
            }
        }
        return true;
    }

    public static bool ContainsXY(Vector3[] vertices, double x, double y, double margin = .0001)
    {
        if (vertices.Length < 3) return false;
        var inside = false;
        var previous = XY(vertices[^1]);
        foreach (var vertex in vertices)
        {
            var current = XY(vertex);
            if (UpdateContainment(previous, current, x, y, margin, ref inside)) return true;
            previous = current;
        }
        return inside;
    }

    public static bool Contains(Vector2[] vertices, Vector2 point, double margin)
    {
        if (vertices.Length < 3) return false;
        var inside = false;
        var previous = vertices[^1];
        foreach (var current in vertices)
        {
            if (UpdateContainment(previous, current, point.X, point.Y, margin, ref inside)) return true;
            previous = current;
        }
        return inside;
    }

    private static bool UpdateContainment(Vector2 a, Vector2 b, double x, double y, double margin, ref bool inside)
    {
        if ((a.Y > y) != (b.Y > y) && x < a.X + (b.X - (double)a.X) * (y - a.Y) / (b.Y - (double)a.Y)) inside = !inside;
        return NearSegment(a, b, x, y, Math.Max(margin, EdgeTolerance));
    }

    public static bool ContainsTriangle(Vector3[] contour, Vector3 a, Vector3 b, Vector3 c)
    {
        if (!ContainsXY(contour, a.X, a.Y) || !ContainsXY(contour, b.X, b.Y) || !ContainsXY(contour, c.X, c.Y)) return false;
        var minX = Math.Min(a.X, Math.Min(b.X, c.X)); var maxX = Math.Max(a.X, Math.Max(b.X, c.X));
        var minY = Math.Min(a.Y, Math.Min(b.Y, c.Y)); var maxY = Math.Max(a.Y, Math.Max(b.Y, c.Y));
        var p = XY(a); var q = XY(b); var r = XY(c);
        var previous = XY(contour[^1]);
        foreach (var vertex in contour)
        {
            var current = XY(vertex);
            // Omit a grid triangle that reaches the boundary rather than bridging a narrow recess.
            if (Math.Max(previous.X, current.X) >= minX - EdgeTolerance && Math.Min(previous.X, current.X) <= maxX + EdgeTolerance &&
                Math.Max(previous.Y, current.Y) >= minY - EdgeTolerance && Math.Min(previous.Y, current.Y) <= maxY + EdgeTolerance &&
                (Intersect(previous, current, p, q) || Intersect(previous, current, q, r) || Intersect(previous, current, r, p))) return false;
            previous = current;
        }
        return true;
    }

    private static bool Intersect(Vector2 a, Vector2 b, Vector2 c, Vector2 d)
    {
        var abTolerance = Vector2.Distance(a, b) * EdgeTolerance;
        var cdTolerance = Vector2.Distance(c, d) * EdgeTolerance;
        var cSide = Sign(Cross(a, b, c), abTolerance);
        var dSide = Sign(Cross(a, b, d), abTolerance);
        var aSide = Sign(Cross(c, d, a), cdTolerance);
        var bSide = Sign(Cross(c, d, b), cdTolerance);
        return cSide * dSide < 0 && aSide * bSide < 0 ||
            cSide == 0 && NearSegment(a, b, c.X, c.Y, EdgeTolerance) || dSide == 0 && NearSegment(a, b, d.X, d.Y, EdgeTolerance) ||
            aSide == 0 && NearSegment(c, d, a.X, a.Y, EdgeTolerance) || bSide == 0 && NearSegment(c, d, b.X, b.Y, EdgeTolerance);
    }

    private static bool NearSegment(Vector2 a, Vector2 b, double x, double y, double margin)
    {
        if (x < Math.Min(a.X, b.X) - margin || x > Math.Max(a.X, b.X) + margin ||
            y < Math.Min(a.Y, b.Y) - margin || y > Math.Max(a.Y, b.Y) + margin) return false;
        var dx = b.X - (double)a.X;
        var dy = b.Y - (double)a.Y;
        var square = dx * dx + dy * dy;
        var t = square > 0 ? Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / square, 0, 1) : 0;
        var deltaX = x - (a.X + t * dx);
        var deltaY = y - (a.Y + t * dy);
        return deltaX * deltaX + deltaY * deltaY <= margin * margin;
    }

    private static int Sign(double value, double tolerance) => value < -tolerance ? -1 : value > tolerance ? 1 : 0;
    private static Vector2 XY(Vector3 point) => new(point.X, point.Y);
    private static double Cross(Vector2 a, Vector2 b, Vector2 c) =>
        (b.X - (double)a.X) * (c.Y - (double)a.Y) - (b.Y - (double)a.Y) * (c.X - (double)a.X);
}
