using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SubTerra.Models;
using SubTerra.Rendering;
using SubTerra.Services;
using SubTerra.ViewModels;
using SubTerra.Views;
using Xunit;

namespace SubTerra.Tests;

public sealed class RoomWorkflowTests
{
    [Fact]
    public Task PackagedClassroomOpensWithACurrentPlanForGuests() => ScanControlTests.OnSta(async () =>
    {
        using var vm = Vm(new(false));
        await vm.OpenAsync(Path.Combine(AppContext.BaseDirectory, "ScanExamples", "Classroom.subterra"));
        Assert.False(vm.HasNotification, vm.Notification);
        Assert.True(vm.RoomPlanVisible);
        Assert.False(vm.RoomIsStale);
        Assert.InRange(vm.CurrentRoomPlan!.AreaSquareMeters, 29.8, 30.2);
        vm.SelectWorkspaceViewCommand.Execute("План 2D");
        Assert.True(vm.IsPlanView);
        Assert.False(vm.CanExportRoomPlan);
    });

    [Fact]
    public Task SwitchingRoomsPreservesOtherPlansAndGuestAccess() => ScanControlTests.OnSta(async () =>
    {
        using var files = new Files(); var project = await RoomPlannerTests.TwoRooms(); var path = Path.Combine(files.Directory, "rooms.subterra");
        await new SessionStorage().SaveAsync(path, project.ToSession(), 1);
        using var vm = Vm(); await vm.OpenAsync(path); Assert.Equal(2, vm.SavedRooms.Count);
        var firstId = vm.SelectedRoomId; var secondId = vm.SavedRooms.First(r => r.Id != firstId).Id;
        var second = vm.SavedRooms.First(r => r.Id == secondId).Plan;
        await vm.InsertRoomVertexCommand.ExecuteAsync(); Assert.Equal(5, vm.RoomVertices.Count);
        vm.SelectedRoomId = secondId; Assert.Equal(4, vm.RoomVertices.Count);
        vm.RoomName = "Лаборатория"; vm.RoomFloor = "Первый этаж"; vm.ApplyRoomIdentityCommand.Execute(null);
        vm.SelectedRoomId = firstId; Assert.Equal(5, vm.RoomVertices.Count); Assert.True(vm.HasRoomEdits);
        vm.ShowAllRooms = true; Assert.NotNull(vm.RoomOutline); Assert.True(vm.RoomOutline!.Positions!.Count > 24);
        Assert.True(await vm.SaveAsync(path));
        using var guest = Vm(new(false)); await guest.OpenAsync(path); guest.SelectedRoomId = secondId;
        Assert.Equal("Лаборатория", guest.RoomName); Assert.Equal("Первый этаж", guest.RoomFloor);
        Assert.False(guest.HasUnsavedChanges); Assert.False(guest.NewRoomCommand.CanExecute(null)); Assert.False(guest.ApplyRoomIdentityCommand.CanExecute(null));
        Assert.False(guest.HasNotification, guest.Notification);
        Assert.Equal(second.FloorContour, guest.SavedRooms.First(r => r.Id == secondId).Plan.FloorContour);
    });

    [Fact]
    public Task ManualRoomEditingSupportsHistoryPersistenceAndExplicitReset() => ScanControlTests.OnSta(async () =>
    {
        using var files = new Files(); using var vm = Vm(); await Prepare(vm); await vm.BuildRoomAsync();
        var area = vm.RoomAreaText; vm.RoomVertexIndex = 0;
        await vm.InsertRoomVertexCommand.ExecuteAsync(); Assert.True(vm.HasRoomEdits); Assert.Equal(5, vm.RoomVertices.Count);
        await vm.BuildRoomAsync(); Assert.True(vm.HasRoomEdits); Assert.Equal(5, vm.RoomVertices.Count); Assert.NotEmpty(vm.RoomBuildMessage);
        vm.RoomOpeningStart = .1; vm.RoomOpeningEnd = .4;
        await vm.AddRoomOpeningCommand.ExecuteAsync(); Assert.Single(vm.RoomOpenings);
        await vm.UndoProjectCommand.ExecuteAsync(); Assert.Empty(vm.RoomOpenings);
        await vm.RedoProjectCommand.ExecuteAsync(); Assert.Single(vm.RoomOpenings);
        var path = Path.Combine(files.Directory, "edited.subterra"); Assert.True(await vm.SaveAsync(path));
        using var restored = Vm(); await restored.OpenAsync(path);
        Assert.True(restored.HasRoomEdits); Assert.Equal(5, restored.RoomVertices.Count); Assert.Single(restored.RoomOpenings);
        restored.ResetRoomEditsCommand.Execute(null); Assert.False(restored.HasRoomEdits); Assert.Equal(4, restored.RoomVertices.Count);
        Assert.Equal(area, restored.RoomAreaText); await restored.UndoProjectCommand.ExecuteAsync(); Assert.True(restored.HasRoomEdits);
        Assert.False(restored.HasNotification, restored.Notification);
    });

    private static MainViewModel Vm(TestAccess? access = null, WorkspaceStateStore? store = null) => new(
        new WorkspaceFeatureTests.MemoryScanSource(), new SessionStorage(), access: access ?? new(), interaction: new TestInteraction(), workspaceStore: store);
    private static async Task Prepare(MainViewModel vm)
    {
        await vm.ImportAsync(StructureAnalysisTests.ClassroomPath, new(ScanUnit.Meters, LocalOrigin: false)); await vm.AnalyzeStructureAsync();
        foreach (var surface in vm.StructureSurfaces.Where(s => s.Kind != StructureSurfaceKind.Unknown).ToArray())
        { vm.SelectedStructureSurface = vm.StructureSurfaces.Single(s => s.Id == surface.Id); vm.ConfirmStructureSurfaceCommand.Execute(null); }
    }

    [Fact]
    public Task BuildSaveOpenClipReviewAndUndoPreserveTheRoomAndItsSource() => ScanControlTests.OnSta(async () =>
    {
        using var files = new Files(); using var vm = Vm(); await Prepare(vm);
        var path = Path.Combine(files.Directory, "room.subterra"); Assert.True(await vm.SaveAsync(path));
        vm.RoomName = "Аудитория 101"; await vm.BuildRoomCommand.ExecuteAsync();
        Assert.False(vm.HasNotification, vm.Notification); Assert.True(vm.HasRoom); Assert.False(vm.RoomIsStale); Assert.True(vm.RoomVisible);
        Assert.NotNull(vm.RoomOutline); Assert.Equal(4, vm.RoomPlanPoints!.Count); Assert.True(vm.HasUnsavedChanges);
        Assert.True(await vm.SaveAsync(path)); vm.ShowRoom = false; Assert.False(vm.RoomVisible); Assert.False(vm.HasUnsavedChanges); vm.ShowRoom = true;
        vm.ClipOffset = 1.5; vm.ClipEnabled = true; Assert.All(vm.RoomOutline!.Positions!, p => Assert.True(p.Z <= 1.5001f)); vm.ClipEnabled = false;
        vm.SelectedStructureSurface = vm.StructureSurfaces.First(s => s.Kind == StructureSurfaceKind.Wall); vm.RejectStructureSurfaceCommand.Execute(null);
        Assert.True(vm.RoomIsStale); Assert.False(vm.RoomVisible); Assert.Null(vm.RoomOutline);
        await vm.UndoProjectCommand.ExecuteAsync(); Assert.False(vm.RoomIsStale); Assert.NotNull(vm.RoomOutline);
        vm.ObjectX = 1; await vm.ApplyObjectCommand.ExecuteAsync(); Assert.True(vm.RoomIsStale);
        await vm.UndoProjectCommand.ExecuteAsync(); Assert.False(vm.RoomIsStale);
        using var restored = Vm(); await restored.OpenAsync(path); Assert.True(restored.HasRoom); Assert.False(restored.RoomIsStale); Assert.Equal("Аудитория 101", restored.RoomName);
        Assert.Equal(3747, (await new SessionStorage().LoadAsync(path)).Project!.Active!.Source.Points.Length);
        vm.RemoveRoomCommand.Execute(null); Assert.False(vm.HasRoom); await vm.UndoProjectCommand.ExecuteAsync(); Assert.True(vm.HasRoom);
    });

    [Fact]
    public Task OpeningADraftRoomStartsInTheOriginalPointCloud() => ScanControlTests.OnSta(async () =>
    {
        using var files = new Files();
        var project = await RoomPlannerTests.PlannedRoom();
        var document = project.Structure!;
        var result = document.Result with
        {
            Options = document.Result.Options with { UseNeuralClasses = true },
            Surfaces = document.Result.Surfaces.Select(surface => surface with
            {
                IsDraftSupport = surface.Review == StructureReviewState.Confirmed
            }).ToArray()
        };
        document = document with { Result = result, Algorithm = StructureAnalysisResult.NeuralAlgorithm };
        var room = document.Room!;
        document = document with { Room = room with { SourceSignature = RoomPlanner.Signature(document, room.SurfaceIds) } };
        var file = Path.Combine(files.Directory, "draft.subterra");
        await new SessionStorage().SaveAsync(file, (project with { Structure = document }).ToSession(), 1);

        using var guest = Vm(new(false));
        await guest.OpenAsync(file);
        Assert.False(guest.HasNotification, guest.Notification);
        Assert.True(guest.RoomPlanVisible);
        Assert.True(guest.IsPoints);
        Assert.Equal(project.PointCount, guest.RenderedPointCount);
        Assert.Contains("проверено: 0", guest.StructureCountsText);
    });

    [Fact]
    public Task PlanPngExportsTheCurrentRoomAtA4AndRequiresAdmin() => ScanControlTests.OnSta(async () =>
    {
        using var files = new Files(); using var vm = Vm(); await Prepare(vm); await vm.BuildRoomAsync();
        Assert.True(vm.CanExportRoomPlan);
        var png = Path.Combine(files.Directory, "room.png");
        await vm.ExportRoomPlanAsync(png);
        using (var stream = File.OpenRead(png))
        {
            var frame = Assert.Single(new PngBitmapDecoder(stream, BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames);
            Assert.Equal(3508, frame.PixelWidth);
            Assert.Equal(2480, frame.PixelHeight);
            Assert.InRange(frame.DpiX, 299.95, 300.05);
            Assert.InRange(frame.DpiY, 299.95, 300.05);
        }
        var overlay = Path.Combine(files.Directory, "room-scan.png");
        await vm.ExportRoomPlanAsync(overlay, includeScan: true);
        Assert.False(vm.HasNotification, vm.Notification);
        Assert.False(File.ReadAllBytes(png).SequenceEqual(File.ReadAllBytes(overlay)));
        var project = Path.Combine(files.Directory, "room.subterra"); Assert.True(await vm.SaveAsync(project));
        using var guest = Vm(new(false)); await guest.OpenAsync(project);
        var forbidden = Path.Combine(files.Directory, "forbidden.png");
        Assert.False(guest.CanExportRoomPlan); await guest.ExportRoomPlanAsync(forbidden, includeScan: true); Assert.False(File.Exists(forbidden));
        vm.SelectedStructureSurface = vm.StructureSurfaces.First(s => s.Kind == StructureSurfaceKind.Wall);
        vm.RejectStructureSurfaceCommand.Execute(null);
        Assert.False(vm.CanExportRoomPlan); await vm.ExportRoomPlanAsync(forbidden); Assert.False(File.Exists(forbidden));
    });

    [Fact]
    public async Task PlanProjectionKeepsTheHighestVisibleMeasurementBelowTheCut()
    {
        var project = await RoomPlannerTests.PlannedRoom();
        var room = project.Structure!.Room!;
        var contour = room.FloorContour;
        var x = contour.Average(p => p.X);
        var y = (contour.Max(p => p.Y) + contour.Average(p => p.Y)) / 2;
        var z = contour.Average(p => p.Z);
        var source = new ImportedScan
        {
            Metadata = project.Active!.Source.Metadata,
            Points = [new(x-1,y,z,1), new(x-1,y,z+.8f,1), new(x-1,y,z+2.9f,1),
                new(x-1,y,z+1.5f,1), new(x+100,y,z+.6f,1)],
            Colors = [0x110000, 0x2244DD, 0xFFFFFF, 0x00FF00, 0xFF0088]
        };
        var obj = project.Active! with { Source = source, Transform = new(1), Mask = new([true, true, true, false, true]) };
        project = project with { Objects = [obj, obj with { Id = Guid.NewGuid(), Mask = null, IsVisible = false }] };
        var image = RoomScanProjection.Create(project, room);
        var pixels = new uint[image.PixelWidth * image.PixelHeight];
        image.CopyPixels(pixels, image.PixelWidth * 4, 0);
        Assert.Equal(0xFF2244DDu, Assert.Single(pixels, color => color != 0));
        var column = (int)((x - (double)contour.Min(p => p.X)) / (contour.Max(p => p.X) - (double)contour.Min(p => p.X)) * image.PixelWidth);
        var row = (int)((contour.Max(p => p.Y) - (double)y) / (contour.Max(p => p.Y) - (double)contour.Min(p => p.Y)) * image.PixelHeight);
        Assert.Equal(0xFF2244DDu, pixels[row * image.PixelWidth + column]);
    }

    [Fact]
    public Task GuestAndRevokedAccessCannotCreateOrDeleteARoom() => ScanControlTests.OnSta(async () =>
    {
        using var files = new Files(); var path = Path.Combine(files.Directory, "room.subterra"); var access = new TestAccess();
        using var admin = Vm(access); await Prepare(admin); await admin.BuildRoomAsync(); Assert.True(await admin.SaveAsync(path));
        using var guest = Vm(new(false)); await guest.OpenAsync(path); Assert.True(guest.HasRoom); Assert.True(guest.RoomVisible);
        Assert.False(guest.BuildRoomCommand.CanExecute(null)); Assert.False(guest.RemoveRoomCommand.CanExecute(null));
        await guest.BuildRoomAsync(); guest.RemoveRoomCommand.Execute(null); Assert.True(guest.HasRoom); Assert.False(guest.HasUnsavedChanges);
        access.Logout(); admin.RemoveRoomCommand.Execute(null); Assert.True(admin.HasRoom); Assert.False(admin.CanBuildRoom);
    });

    [Fact]
    public Task FailedAndCancelledBuildsDoNotInventRoomData() => ScanControlTests.OnSta(async () =>
    {
        using var vm = Vm(); await vm.ImportAsync(StructureAnalysisTests.ClassroomPath, new(ScanUnit.Meters)); await vm.AnalyzeStructureAsync();
        await vm.BuildRoomAsync(); Assert.False(vm.HasRoom); Assert.NotEmpty(vm.RoomBuildMessage);
        await Prepare(vm); var pending = vm.BuildRoomAsync(); vm.CancelOperation(); await pending;
        Assert.False(vm.HasRoom); Assert.False(vm.IsBusy); Assert.False(vm.HasNotification, vm.Notification);
    });

    [Fact]
    public Task RecoveryRestoresTheRoomAndPanelBindingsWithoutOpeningAWindow() => ScanControlTests.OnSta(async () =>
    {
        using var files = new Files(); var store = new WorkspaceStateStore(files.Directory);
        using (var vm = Vm(store: store)) { await Prepare(vm); await vm.BuildRoomAsync(); await vm.AutoSaveAsync(); Assert.True(store.HasRecovery); }
        using var restored = Vm(store: new WorkspaceStateStore(files.Directory)); await restored.RestoreRecoveryAsync();
        Assert.True(restored.HasRoom); Assert.False(restored.RoomIsStale); Assert.False(restored.HasNotification, restored.Notification);
        var panel = new RoomPlanPanel { DataContext = restored, Width = 300, Height = 1000, Foreground = Brushes.White };
        panel.Measure(new Size(300, 1000)); panel.Arrange(new Rect(0, 0, 300, 1000)); panel.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.DataBind);
        void Expand(DependencyObject element)
        {
            if (element is Expander expander) expander.IsExpanded = true;
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++) Expand(VisualTreeHelper.GetChild(element, i));
        }
        Expand(panel); panel.UpdateLayout(); await Dispatcher.Yield(DispatcherPriority.DataBind);
        void Check(DependencyObject root)
        {
            var values = root.GetLocalValueEnumerator();
            while (values.MoveNext()) { var binding = BindingOperations.GetBindingExpressionBase(root, values.Current.Property); if (binding is not null) Assert.False(binding.HasError, $"{root.GetType().Name}.{values.Current.Property.Name}"); }
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) Check(VisualTreeHelper.GetChild(root, i));
        }
        Check(panel);
        var folder = Environment.GetEnvironmentVariable("SUBTERRA_UI_PREVIEW_DIR");
        if (!string.IsNullOrWhiteSpace(folder))
        {
            Directory.CreateDirectory(folder); var root = new Border { Background = new SolidColorBrush(Color.FromRgb(18, 30, 40)), Child = panel, Padding = new Thickness(16) };
            root.Measure(new Size(332, 1032)); root.Arrange(new Rect(0, 0, 332, 1032)); root.UpdateLayout();
            ThemeRenderingTests.CheckReadableText(root);
            var bitmap = new RenderTargetBitmap(498, 1548, 144, 144, PixelFormats.Pbgra32); bitmap.Render(root);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); using var stream = File.Create(Path.Combine(folder, "room-plan.png")); encoder.Save(stream);
        }
    });
    private sealed class Files : IDisposable
    {
        public string Directory { get; } = WorkspaceFeatureTests.TemporaryDirectory();
        public void Dispose() => System.IO.Directory.Delete(Directory, true);
    }
}
