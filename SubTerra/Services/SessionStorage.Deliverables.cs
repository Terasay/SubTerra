using System.Globalization;
using System.IO;
using System.Numerics;
using System.Text;
using System.Windows.Media.Imaging;
using SubTerra.Models;
using SubTerra.Rendering;

namespace SubTerra.Services;

public sealed partial class SessionStorage
{
    internal Task ExportTechnicalReportAsync(string path, TechnicalReport report, CancellationToken token) => Task.Run(() =>
    {
        if (!Path.GetExtension(path).Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Для технического отчёта нужен файл .pdf.", nameof(path));
        AtomicWrite(path, temporary =>
        {
            using var output = File.Create(temporary);
            TechnicalReportPdf.Write(output, report, token);
        }, token);
    }, token);

    public void ExportRoomPlanPng(string path, RoomPlan plan, string? floor = null, string? note = null,
        BitmapSource? projection = null, CancellationToken token = default)
    {
        if (!Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Для чертежа нужен файл .png.", nameof(path));
        AtomicWrite(path, temporary =>
        {
            using var output = File.Create(temporary);
            RoomPlanPng.Write(output, plan, floor, note, projection);
        }, token);
    }

    public Task<int> ExportSceneTrainingCsvAsync(string path, ScanProject project, CancellationToken token = default) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        if (!Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Для обучающей разметки нужен файл .csv.", nameof(path));
        if (project.SceneUnderstanding is not { } original || SceneUnderstandingService.Refresh(project, original) is not { IsStale: false } stored)
            throw new InvalidOperationException("Для экспорта нужна актуальная разметка сцены.");

        SceneUnderstandingService.Validate(project, stored);
        var reviewed = stored.Regions.Where(region => region.ReviewedClass is not (null or SceneClass.Unknown))
            .ToDictionary(region => region.Id, region => region.ReviewedClass!.Value);
        if (reviewed.Count == 0)
            throw new InvalidOperationException("Подтвердите или исправьте хотя бы одну область для экспорта.");
        var stamps = stored.Inputs.ToDictionary(stamp => stamp.ObjectId);
        var sources = project.Objects.Where(scan => scan.IsVisible && scan.PointCount > 0).ToDictionary(
            scan => scan.Id, scan => (Scan: scan, Matrix: scan.Matrix, Capture: PersonCaptureIdentity.CaptureSource(scan.Source, token)));
        var labeledCount = 0;
        AtomicWrite(path, temporary =>
        {
            using var writer = new StreamWriter(temporary, append: false, new UTF8Encoding(false));
            writer.WriteLine("capture_id,source_sha256,point_index,x_m,y_m,z_m,r,g,b,label");
            foreach (var point in stored.Points)
            {
                token.ThrowIfCancellationRequested();
                var source = sources[point.Source.ObjectId];
                var index = point.Source.PointIndex;
                var position = Vector3.Transform(source.Scan.Source.Points[index].Position, source.Matrix);
                var color = source.Scan.Source.Colors.Length > 0 ? source.Scan.Source.Colors[index] : (uint?)null;
                var rgb = color is { } c ? FormattableString.Invariant($"{c >> 16 & 255},{c >> 8 & 255},{c & 255}") : ",,";
                var label = reviewed.TryGetValue(point.RegionId, out var kind) ? kind.ToString() : "";
                if (label.Length > 0) labeledCount++;
                writer.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{source.Capture},{stamps[point.Source.ObjectId].PointsHash},{index},{position.X:R},{position.Y:R},{position.Z:R},{rgb},{label}"));
            }
        }, token);
        return labeledCount;
    }, token);
}
