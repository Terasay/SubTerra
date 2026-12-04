using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SubTerra.Models;
using SubTerra.Services;

namespace SubTerra.Rendering;

public static class RoomScanProjection
{
    public const double CutHeight = 1.8;

    public static BitmapSource Create(ScanProject project, RoomPlan room, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var surfaces = project.Structure?.Result.Surfaces;
        var floor = surfaces?.FirstOrDefault(s => s.Id == room.FloorSurfaceId)
            ?? throw new InvalidDataException("Для проекции нужна опорная плоскость пола.");
        var ceiling = surfaces?.FirstOrDefault(s => s.Id == room.CeilingSurfaceId);
        var xMin = (double)room.FloorContour.Min(p => p.X);
        var xMax = (double)room.FloorContour.Max(p => p.X);
        var yMin = (double)room.FloorContour.Min(p => p.Y);
        var yMax = (double)room.FloorContour.Max(p => p.Y);
        var cellSize = Math.Max(.025, Math.Max(xMax - xMin, yMax - yMin) / 1400);
        var width = Math.Max(1, (int)Math.Ceiling((xMax - xMin) / cellSize));
        var height = Math.Max(1, (int)Math.Ceiling((yMax - yMin) / cellSize));
        var pixelsPerX = width / (xMax - xMin);
        var pixelsPerY = height / (yMax - yMin);
        var pixels = new uint[width * height];
        var highest = new float[pixels.Length];
        Array.Fill(highest, float.NegativeInfinity);
        var hasPoints = false;

        foreach (var scan in project.Objects.Where(o => o.IsVisible))
        {
            var matrix = scan.Matrix;
            var source = scan.Source;
            for (var i = 0; i < source.Points.Length; i++)
            {
                if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                if (!scan.Includes(i)) continue;
                var p = Vector3.Transform(source.Points[i].Position, matrix);
                if (p.X < xMin || p.X > xMax || p.Y < yMin || p.Y > yMax) continue;
                var relativeZ = p.Z - floor.HeightAt(p.X, p.Y);
                if (relativeZ < -.06 || relativeZ > CutHeight ||
                    ceiling is not null && p.Z > ceiling.HeightAt(p.X, p.Y) - .2 || !RoomTopology.ContainsXY(room, p)) continue;

                var x = Math.Min(width - 1, (int)((p.X - xMin) * pixelsPerX));
                var y = Math.Min(height - 1, (int)((yMax - p.Y) * pixelsPerY));
                var cell = y * width + x;
                if (p.Z <= highest[cell]) continue;
                highest[cell] = p.Z;
                pixels[cell] = 0xFF000000u | (source.Colors.Length > 0 ? source.Colors[i] : 0x808080u);
                hasPoints = true;
            }
        }
        if (!hasPoints) throw new InvalidDataException("В выбранной комнате нет видимых точек в диапазоне высот проекции.");
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }
}
