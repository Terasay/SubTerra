using System.IO;
using System.Numerics;
using System.Windows.Controls;
using System.Windows.Threading;
using SubTerra.Models;
using SubTerra.Services;
using SubTerra.ViewModels;
using SubTerra.Views;
using Xunit;

namespace SubTerra.Tests;

public sealed class SpatialAnalysisTests
{
    [Fact]
    public void RepeatedScanMatchesAfterApplyingTransformAndMask()
    {
        var reference = Scan(Vector3.Zero, Vector3.UnitX, Vector3.UnitY);
        var active = Scan(new(5, 0, 0), new(5, -1, 0), new(6, 0, 0), new(10, 10, 10)) with
        { Transform = new(0, -5, 0, RotateZ: 90), Mask = new([true, true, true, false]) };
        var result = ScanDeviationAnalyzer.Compare(active, reference, .01, .125, null, default);
        Assert.Equal(3, result.ToReference.Points.Length);
        Assert.Equal(3, result.ToReference.WithinTolerance);
        Assert.Equal(3, result.ToActive.WithinTolerance);
        Assert.InRange(result.ToReference.RmsMeters!.Value, 0, .00001);
        Assert.Equal(0, result.ToReference.NoNeighbor);
        Assert.Equal(4, active.Source.Points.Length);
    }

    [Fact]
    public void ComparisonSeparatesKnownMovementFromAreasWithoutNeighbors()
    {
        var baseline = Scan(Vector3.Zero, new(1, 0, 0), new(2, 0, 0), new(3, 0, 0));
        var active = Scan(Vector3.Zero, new(1, 0, .0625f), new(2, 0, .125f), new(5, 0, 0), new(6, 0, 0));
        var result = ScanDeviationAnalyzer.Compare(active, baseline, .025, .125, null, default);
        foreach (var direction in new[] { result.ToReference, result.ToActive })
        {
            Assert.Equal(1, direction.WithinTolerance);
            Assert.Equal(2, direction.AboveTolerance);
            Assert.Equal(.0625, direction.Points[1].DistanceMeters);
            Assert.Equal(.125, direction.Points[2].DistanceMeters);
            Assert.Null(direction.Points[3].DistanceMeters);
        }
        Assert.Equal(2, result.ToReference.NoNeighbor);
        Assert.Equal(1, result.ToActive.NoNeighbor);
        Assert.InRange(result.ToReference.RmsMeters!.Value, .080, .082);
    }

    [Fact]
    public void NearestNeighborsMatchBruteForceAndHonorCancellation()
    {
        var random = new Random(12);
        Vector3[] Points(int count) => Enumerable.Range(0, count).Select(i =>
            new Vector3(random.NextSingle(), random.NextSingle(), i % 2 == 0 ? 0 : random.NextSingle())).ToArray();
        var first = Points(417);
        var second = Points(519);
        const double radius = .25;
        var result = ScanDeviationAnalyzer.Compare(Scan(first), Scan(second), .05, radius, null, default);
        Check(result.ToReference, first, second);
        Check(result.ToActive, second, first);
        Assert.ThrowsAny<OperationCanceledException>(() =>
            ScanDeviationAnalyzer.Compare(Scan(first), Scan(second), .05, radius, null, new CancellationToken(true)));

        static void Check(DirectedScanComparison actual, Vector3[] query, Vector3[] reference)
        {
            for (var i = 0; i < query.Length; i++)
            {
                var expected = reference.Min(point => Vector3.Distance(query[i], point));
                if (expected <= radius) Assert.InRange(actual.Points[i].DistanceMeters!.Value, expected - .000001, expected + .000001);
                else Assert.Null(actual.Points[i].DistanceMeters);
            }
        }
    }

    [Fact]
    public void PlaneMapUsesSignedDistanceWithinOutlineAndBand()
    {
        var plane = new StructureSurface(1, StructureSurfaceKind.Floor, -Vector3.UnitZ, 3, new(.3f, .3f, 3),
            [new(0, 0, 3), new(1, 0, 3), new(0, 1, 3)], .5, 0, [], StructureReviewState.Confirmed);
        var scan = Scan(new(.2f, .2f, -.02f), new(.3f, .2f, .04f), new(.25f, .2f, 0), new(.8f, .8f, 0),
            new(.2f, .2f, .12f), new(.2f, .2f, .03f)) with { Transform = new(Z: 3), Mask = new([true, true, true, true, true, false]) };
        var result = ScanDeviationAnalyzer.MapPlane(scan, plane, .1, null, default);
        Assert.Equal(3, result.PointCount);
        Assert.Equal(3, result.Points.Length);
        Assert.Equal(Vector3.UnitZ, result.PositiveDirection);
        Assert.InRange(result.Minimum, -.020001, -.019999);
        Assert.InRange(result.Maximum, .039999, .040001);
        Assert.InRange(result.RmsMeters, .02581, .02583);
        Assert.InRange(result.Coverage, .0001, .003);
    }

    [Fact]
    public Task ComparisonPanelPublishesAndInvalidatesMapThroughNormalCommands() => ScanControlTests.OnSta(async () =>
    {
        var directory = WorkspaceFeatureTests.TemporaryDirectory();
        try
        {
            var path = Path.Combine(directory, "room.xyz");
            await File.WriteAllTextAsync(path, "0 0 0\n1 0 0\n0 1 0\n0 0 1\n1 1 1\n");
            using var vm = new MainViewModel(new WorkspaceFeatureTests.MemoryScanSource(), new SessionStorage(), access: new TestAccess());
            await vm.ImportAsync(path, new(ScanUnit.Meters, LocalOrigin: false));
            await vm.ImportAsync(path, new(ScanUnit.Meters, LocalOrigin: false), true);
            vm.SelectProcessingToolCommand.Execute("Сравнение");
            var panel = new ScanProjectPanel { DataContext = vm };
            ThemeRenderingTests.Layout(panel, 268, 720);
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.True(vm.IsComparisonTool);
            Assert.Single(vm.ComparisonTargets);
            var target = Assert.IsType<ComboBox>(panel.FindName("ComparisonReferencePicker"));
            Assert.Equal(vm.ComparisonTargets[0].Id, target.SelectedValue);
            await vm.CompareScansCommand.ExecuteAsync();
            Assert.False(vm.HasNotification, vm.Notification);
            Assert.True(vm.HasScanComparison);
            Assert.True(vm.SpatialMapVisible);
            Assert.False(vm.BaseSceneVisible);
            Assert.Equal(5, vm.SpatialGeometry!.Positions!.Count);
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            ThemeRenderingTests.Layout(panel, 268, 660);
            ThemeRenderingTests.CheckReadableText(panel);
            WorkspacePresentationTests.SavePreview(panel, "scan-comparison.png");
            vm.SelectProcessingToolCommand.Execute("Совмещение");
            Assert.False(vm.SpatialMapVisible);
            Assert.True(vm.BaseSceneVisible);
            vm.SelectProcessingToolCommand.Execute("Сравнение");
            Assert.True(vm.SpatialMapVisible);
            vm.ObjectZ = .06;
            await vm.ApplyObjectCommand.ExecuteAsync();
            Assert.False(vm.HasScanComparison);
            Assert.True(vm.BaseSceneVisible);
            vm.ComparisonRadius = "12";
            Assert.False(vm.CompareScansCommand.CanExecute(null));
            Assert.False(vm.HasEditPreview);
        }
        finally { Directory.Delete(directory, true); }
    });

    [Fact]
    public Task PlanePanelUsesConfirmedSurfaceAndClearsMapWhenSelectionChanges() => ScanControlTests.OnSta(async () =>
    {
        using var vm = new MainViewModel(new WorkspaceFeatureTests.MemoryScanSource(), new SessionStorage(), access: new TestAccess());
        await vm.ImportAsync(StructureAnalysisTests.ClassroomPath, new(ScanUnit.Meters, LocalOrigin: false));
        vm.SelectAnalysisToolCommand.Execute("Поверхности");
        await vm.AnalyzeStructureAsync();
        vm.SelectedStructureSurface = vm.StructureSurfaces.Single(surface => surface.Kind == StructureSurfaceKind.Floor);
        Assert.False(vm.MapPlaneCommand.CanExecute(null));
        vm.ConfirmStructureSurfaceCommand.Execute(null);
        await vm.MapPlaneCommand.ExecuteAsync();
        Assert.False(vm.HasNotification, vm.Notification);
        Assert.True(vm.HasPlaneDeviation);
        Assert.True(vm.SpatialMapVisible);
        Assert.NotEmpty(vm.SpatialGeometry!.Positions!);
        Assert.StartsWith("-100", vm.PlaneScaleNegative);
        Assert.StartsWith("+100", vm.PlaneScalePositive);
        vm.SelectedStructureSurface = vm.StructureSurfaces.Single(surface => surface.Kind == StructureSurfaceKind.Ceiling);
        Assert.False(vm.HasPlaneDeviation);
        Assert.True(vm.BaseSceneVisible);
    });

    private static ScanObject Scan(params Vector3[] points) => new(Guid.NewGuid(), "Scan", new ImportedScan
    {
        Metadata = new("scan.ply", ScanUnit.Meters, ScanUpAxis.Z, 0, 0, 0),
        Points = points.Select(p => new ScanPoint(p.X, p.Y, p.Z, 1)).ToArray()
    });
}
