using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PdfSharp.Pdf.Content;
using PdfSharp.Pdf.Content.Objects;
using PdfSharp.Pdf.IO;
using SubTerra.Models;
using SubTerra.Rendering;
using SubTerra.Services;
using SubTerra.ViewModels;
using Xunit;

namespace SubTerra.Tests;

public sealed class TechnicalReportTests
{
    [Fact]
    public Task ExportIncludesTheCurrentPlanAndDropsItAfterTheSourceMoves() => ScanControlTests.OnSta(async () =>
    {
        var directory = WorkspaceFeatureTests.TemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "report.pdf");
            var classroom = Path.Combine(AppContext.BaseDirectory, "ScanExamples", "Classroom.subterra");
            var storage = new SessionStorage();
            var access = new TestAccess();
            using var vm = new MainViewModel(new WorkspaceFeatureTests.MemoryScanSource(), storage, access: access);
            await vm.OpenAsync(classroom);
            Assert.True(vm.CanExportTechnicalReport);
            Assert.NotNull(vm.CurrentRoomPlan);

            vm.BeginInspection(false);
            vm.SelectInspectionPoint(new(1, 2, 0));
            vm.AnnotationName = "Контрольная точка";
            vm.AddAnnotationCommand.Execute(null);
            Assert.Single(vm.UserAnnotations);
            vm.BeginInspection(true);
            vm.SelectInspectionPoint(Vector3.Zero);
            vm.SelectInspectionPoint(new(3, 4, 0));

            vm.SelectAnalysisToolCommand.Execute("Поверхности");
            vm.SelectedStructureSurface = vm.StructureSurfaces.Single(surface => surface.Kind == StructureSurfaceKind.Floor);
            await vm.MapPlaneCommand.ExecuteAsync();
            Assert.True(vm.HasPlaneDeviation);

            var project = ScanProject.FromSession(await storage.LoadAsync(classroom));
            var view = ScanImageRenderer.Render(project, new(new(11, -8, 8), new(-8, 10.5f, -6.5f), Vector3.UnitZ, 41), 640);
            Assert.Contains(view.Depth, float.IsFinite);
            var viewport = BitmapSource.Create(view.Size, view.Size, 96, 96, PixelFormats.Rgb24, null, view.Rgb, view.Size * 3);
            await vm.ExportTechnicalReportAsync(path, viewport);
            Assert.False(vm.HasNotification, vm.Notification);
            using (var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Import))
            {
                Assert.Equal(3, pdf.PageCount);
                Assert.True(pdf.Pages[0].Width < pdf.Pages[0].Height);
                Assert.True(pdf.Pages[1].Width > pdf.Pages[1].Height);
                var imageWidth = RoomPlanPng.PixelWidth * 72 / RoomPlanPng.Dpi;
                var instructions = ContentReader.ReadContent(pdf.Pages[1]);
                Assert.Contains(instructions.OfType<COperator>(), op => op.Name == "cm" &&
                    op.Operands[0] is CReal real && Math.Abs(real.Value - imageWidth) < .1);
            }

            var preview = Environment.GetEnvironmentVariable("SUBTERRA_PDF_PREVIEW_DIR");
            if (!string.IsNullOrWhiteSpace(preview))
            {
                Directory.CreateDirectory(preview);
                File.Copy(path, Path.Combine(preview, "technical-report-example.pdf"), overwrite: true);
            }

            vm.ObjectX = 1;
            await vm.ApplyObjectCommand.ExecuteAsync();
            Assert.True(vm.RoomIsStale);
            Assert.False(vm.HasPlaneDeviation);
            await vm.ExportTechnicalReportAsync(path);
            Assert.False(vm.HasNotification, vm.Notification);
            using (var pdf = PdfReader.Open(path, PdfDocumentOpenMode.Import)) Assert.Equal(2, pdf.PageCount);

            access.Logout();
            var restricted = Path.Combine(directory, "guest.pdf");
            Assert.False(vm.CanExportTechnicalReport);
            await vm.ExportTechnicalReportAsync(restricted);
            Assert.False(File.Exists(restricted));
        }
        finally { Directory.Delete(directory, recursive: true); }
    });
}
