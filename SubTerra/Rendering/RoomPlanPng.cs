using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SubTerra.Models;

namespace SubTerra.Rendering;

public static class RoomPlanPng
{
    public const int PixelWidth = 3508;
    public const int PixelHeight = 2480;
    public const double Dpi = 300;
    private const double DipPerMeterAtFullScale = 96 / .0254;
    private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("ru-RU");
    private static readonly Brush Ink = Brush(0x182839);
    private static readonly Brush Muted = Brush(0x465C70);
    private static readonly Brush Rule = Brush(0xCED9E2);
    private static readonly Brush Background = Brush(0xFFFFFF);
    private static readonly Brush MissingScan = MissingScanBrush();
    private static readonly Pen Wall = FrozenPen(Ink, 3.5);
    private static readonly Pen Dimension = FrozenPen(Muted, .85);
    private static readonly Pen Confirmed = FrozenPen(Brush(0x087875), 2.4);
    private static readonly Pen Inferred = FrozenPen(Brush(0xA45617), 2, DashStyles.Dash);
    private static readonly Typeface Regular = new("Segoe UI");
    private static readonly Typeface Semibold = new(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

    public static void Write(Stream output, RoomPlan plan, string? floor = null, string? note = null, BitmapSource? projection = null)
    {
        var vertices = plan.FloorContour;
        if (vertices.Length is < 3 or > 24 || vertices.Any(p => !InspectionPoint.From(p).IsValid) ||
            plan.AreaSquareMeters <= 0 || plan.Gaps.Any(g => g.EdgeIndex < 0 || g.EdgeIndex >= vertices.Length ||
                !double.IsFinite(g.Start) || !double.IsFinite(g.End) || g.Start < 0 || g.End > 1 || g.Start >= g.End))
            throw new InvalidDataException("Невозможно построить чертёж из этого контура.");

        var width = PixelWidth * 96 / Dpi;
        var height = PixelHeight * 96 / Dpi;
        var plot = new Rect(105, 200, 640, 407);
        var minX = (double)vertices.Min(p => p.X); var maxX = (double)vertices.Max(p => p.X);
        var minY = (double)vertices.Min(p => p.Y); var maxY = (double)vertices.Max(p => p.Y);
        var spanX = maxX - minX; var spanY = maxY - minY;
        var denominator = StandardScale(Math.Max(spanX / plot.Width, spanY / plot.Height) * DipPerMeterAtFullScale);
        var scale = DipPerMeterAtFullScale / denominator;
        var screen = vertices.Select(p => new Point(
            plot.X + plot.Width / 2 + (p.X - (minX + maxX) / 2) * scale,
            plot.Y + plot.Height / 2 - (p.Y - (minY + maxY) / 2) * scale)).ToArray();
        var center = new Point(screen.Average(p => p.X), screen.Average(p => p.Y));

        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.NearestNeighbor);
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Background, null, new Rect(0, 0, width, height));
            Text(dc, "ПЛАН ПОМЕЩЕНИЯ", 41, 35, 12, Muted, true);
            Text(dc, plan.Name, 40, 54, 30, Ink, true, 1035);
            Text(dc, string.IsNullOrWhiteSpace(floor) ? "Вид сверху · проектные оси XY" : $"{floor} · вид сверху · оси XY", 41, 99, 14, Muted, maxWidth: 1035);
            dc.DrawLine(new Pen(Rule, 1), new(41, 130), new(width - 41, 130));

            var shape = new StreamGeometry();
            using (var figure = shape.Open())
            {
                figure.BeginFigure(screen[0], true, true);
                figure.PolyLineTo(screen.Skip(1).ToArray(), true, false);
            }
            dc.DrawGeometry(projection is null ? Brush(0xF0F5F9) : MissingScan, null, shape);
            if (projection is not null)
            {
                dc.PushClip(shape);
                dc.DrawImage(projection, new Rect(screen.Min(p => p.X), screen.Min(p => p.Y), spanX * scale, spanY * scale));
                dc.Pop();
                Text(dc, "ПРОЕКЦИЯ СКАНА", 812, 600, 11, Muted, true);
                Text(dc, $"Вид сверху до {RoomScanProjection.CutHeight.ToString("F2", Culture)} м от пола", 812, 618, 12, Ink);
                dc.DrawRectangle(MissingScan, new Pen(Rule, .8), new Rect(812, 642, 20, 10));
                Text(dc, "Нет точек в слое", 839, 637, 11, Muted);
            }
            dc.DrawGeometry(null, Wall, shape);

            for (var i = 0; i < screen.Length; i++)
            {
                var a = screen[i]; var b = screen[(i + 1) % screen.Length];
                var delta = b - a;
                var normal = new Vector(-delta.Y, delta.X);
                normal.Normalize();
                if (Vector.Multiply(normal, a + delta / 2 - center) < 0) normal = -normal;
                DrawEdgeDimension(dc, a, b, normal, EdgeLength(plan, i), i + 1);
                var gaps = plan.Gaps.Where(g => g.EdgeIndex == i).OrderBy(g => g.IsConfirmedOpening).ToArray();
                foreach (var gap in gaps)
                    dc.DrawLine(new Pen(Brush(0xF0F5F9), 4.8), a + delta * gap.Start, a + delta * gap.End);
                foreach (var gap in gaps)
                {
                    var start = a + delta * gap.Start; var end = a + delta * gap.End;
                    var pen = gap.IsConfirmedOpening ? Confirmed : Inferred;
                    dc.DrawLine(pen, start, end);
                    dc.DrawLine(pen, start - normal * 4, start + normal * 4);
                    dc.DrawLine(pen, end - normal * 4, end + normal * 4);
                    if (gap.IsConfirmedOpening && (end - start).Length >= 40)
                        Centered(dc, Meters(EdgeLength(plan, i) * (gap.End - gap.Start)), start + (end - start) / 2 - normal * 14, 10, pen.Brush);
                }
            }

            DrawSchedule(dc, plan);
            DrawScale(dc, scale, denominator);
            dc.DrawLine(new Pen(Rule, 1), new(41, 715), new(width - 41, 715));
            Text(dc, note ?? "Контур по данным сканирования. Сверьте размеры и проёмы контрольным замером.", 41, 733, 12, Muted, maxWidth: 1040);
            Text(dc, "SubTerra · A4 · 300 DPI", 41, 753, 10, Muted);
        }
        var bitmap = new RenderTargetBitmap(PixelWidth, PixelHeight, Dpi, Dpi, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(output);
    }

    private static void DrawEdgeDimension(DrawingContext dc, Point a, Point b, Vector normal, double meters, int index)
    {
        var edge = GeometryText($"{index}  ·  {Meters(meters)}", 11, Ink, true);
        if ((b - a).Length < edge.Width + 12)
        {
            if ((b - a).Length >= 23) Centered(dc, index.ToString(Culture), a + (b - a) / 2 - normal * 12, 9, Muted);
            return;
        }
        var p = a + normal * 25; var q = b + normal * 25;
        dc.DrawLine(Dimension, a + normal * 6, p + normal * 5);
        dc.DrawLine(Dimension, b + normal * 6, q + normal * 5);
        dc.DrawLine(Dimension, p, q);
        var direction = q - p; direction.Normalize();
        var tick = (normal + direction) * 3.5;
        dc.DrawLine(Dimension, p - tick, p + tick);
        dc.DrawLine(Dimension, q - tick, q + tick);
        var labelCenter = p + (q - p) / 2 + normal * 12;
        var angle = Math.Atan2(direction.Y, direction.X) * 180 / Math.PI;
        if (angle > 90) angle -= 180;
        if (angle < -90) angle += 180;
        dc.PushTransform(new RotateTransform(angle, labelCenter.X, labelCenter.Y));
        dc.DrawText(edge, labelCenter - new Vector(edge.Width / 2, edge.Height / 2));
        dc.Pop();
    }

    private static void DrawSchedule(DrawingContext dc, RoomPlan plan)
    {
        double x = 812, y = 153;
        dc.DrawLine(new Pen(Rule, 1), new(791, y), new(791, 696));
        Text(dc, $"Площадь   {plan.AreaSquareMeters.ToString("F2", Culture)} м²", x, y, 16, Ink, true);
        Text(dc, $"Периметр   {Meters(plan.PerimeterMeters)}", x, y + 25, 13, Ink);
        var height = plan.MinimumHeight is { } min && plan.MaximumHeight is { } max ?
            max - min < .02 ? Meters((min + max) / 2) : $"{min.ToString("F2", Culture)}–{Meters(max)}" : "нет данных";
        Text(dc, $"Высота   {height}", x, y + 45, 13, Ink);
        Text(dc, "ДЛИНЫ ГРАНИЦ", x, y + 82, 11, Muted, true);
        for (var i = 0; i < plan.FloorContour.Length; i++)
            Text(dc, $"{i + 1,2}    {Meters(EdgeLength(plan, i))}", x + i / 12 * 125, y + 104 + i % 12 * 19, 12, Ink);

        var confirmed = plan.Gaps.Count(g => g.IsConfirmedOpening);
        dc.DrawLine(Confirmed, new(x, 524), new(x + 28, 524));
        Text(dc, $"Проёмы оператора · {confirmed}", x + 37, 515, 11, Ink);
        dc.DrawLine(Inferred, new(x, 548), new(x + 28, 548));
        Text(dc, $"Возможные проёмы · {plan.Gaps.Length - confirmed}", x + 37, 539, 11, Ink);
        if (plan.IncompleteWallIds.Length > 0)
            Text(dc, $"Границ с неполной высотой · {plan.IncompleteWallIds.Length}", x, 571, 11, Muted, maxWidth: 265);
        Text(dc, "Север не задан", x, 660, 11, Muted);
    }

    private static void DrawScale(DrawingContext dc, double scale, double denominator)
    {
        const double x = 42, y = 674;
        var meters = StandardScale(80 / scale);
        var length = meters * scale;
        dc.DrawRectangle(Ink, null, new Rect(x, y, length / 2, 6));
        dc.DrawRectangle(Background, new Pen(Ink, .8), new Rect(x + length / 2, y, length / 2, 6));
        Text(dc, "0", x, y + 10, 10, Muted);
        Text(dc, $"{meters.ToString("G", Culture)} м", x + length, y + 10, 10, Muted);
        Text(dc, $"1:{denominator:G} при печати A4 в 100%", x + length + 75, y - 3, 11, Muted);
    }

    private static double StandardScale(double minimum)
    {
        var power = Math.Pow(10, Math.Floor(Math.Log10(minimum)));
        return power * new[] { 1d, 2, 2.5, 5, 10 }.First(value => value * power >= minimum);
    }

    private static double EdgeLength(RoomPlan plan, int index)
    {
        var a = plan.FloorContour[index]; var b = plan.FloorContour[(index + 1) % plan.FloorContour.Length];
        return Math.Sqrt(Math.Pow(b.X - (double)a.X, 2) + Math.Pow(b.Y - (double)a.Y, 2));
    }

    private static string Meters(double value) => $"{value.ToString("F2", Culture)} м";
    private static DrawingBrush MissingScanBrush()
    {
        var tile = new Rect(0, 0, 5, 5);
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
        {
            dc.DrawRectangle(Brush(0xEAF1F7), null, tile);
            dc.DrawLine(FrozenPen(Brush(0xA8BDCE), .7), new Point(0, 5), new Point(5, 0));
        }
        var brush = new DrawingBrush(drawing)
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, Viewport = tile,
            ViewboxUnits = BrushMappingMode.Absolute, Viewbox = tile
        };
        brush.Freeze();
        return brush;
    }

    private static SolidColorBrush Brush(uint color)
    {
        var brush = new SolidColorBrush(Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color));
        brush.Freeze();
        return brush;
    }
    private static Pen FrozenPen(Brush brush, double width, DashStyle? dash = null)
    {
        var pen = new Pen(brush, width);
        if (dash is not null) pen.DashStyle = dash;
        pen.Freeze();
        return pen;
    }
    private static FormattedText GeometryText(string text, double size, Brush color, bool strong = false) =>
        new(text, Culture, FlowDirection.LeftToRight, strong ? Semibold : Regular, size, color, Dpi / 96);
    private static void Text(DrawingContext dc, string value, double x, double y, double size, Brush color, bool strong = false, double maxWidth = 0)
    {
        var text = GeometryText(value, size, color, strong);
        if (maxWidth > 0) { text.MaxTextWidth = maxWidth; text.MaxLineCount = 1; text.Trimming = TextTrimming.CharacterEllipsis; }
        dc.DrawText(text, new(x, y));
    }
    private static void Centered(DrawingContext dc, string value, Point center, double size, Brush color)
    {
        var text = GeometryText(value, size, color);
        dc.DrawText(text, center - new Vector(text.Width / 2, text.Height / 2));
    }
}
