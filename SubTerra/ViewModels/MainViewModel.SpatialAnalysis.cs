using System.Globalization;
using System.Windows.Input;
using HelixToolkit;
using HelixToolkit.Maths;
using HelixToolkit.SharpDX;
using SubTerra.Localization;
using SubTerra.Models;
using SubTerra.Services;

namespace SubTerra.ViewModels;

public sealed partial class MainViewModel
{
    private Guid _comparisonTargetId;
    private string _comparisonTolerance = "30", _comparisonRadius = "250", _planeBand = "100";
    private bool _showSpatialMap, _reverseComparison;
    private ScanComparison? _scanComparison;
    private PlaneDeviation? _planeDeviation;
    private ScanObject? _mapActive, _mapReference;
    private StructureSurface? _mapPlane;
    private double _mapLower, _mapUpper;

    public IReadOnlyList<ScanObjectItem> ComparisonTargets => ScanObjects
        .Where(item => item.Id != _scanProject?.ActiveObjectId && item.IsVisible && item.PointCount > 0).ToArray();
    private ScanObject? ComparisonTarget => _scanProject?.Objects.FirstOrDefault(obj => obj.Id == ComparisonTargetId && obj.IsVisible);
    public Guid ComparisonTargetId
    {
        get => ComparisonTargets.Any(item => item.Id == _comparisonTargetId) ? _comparisonTargetId : ComparisonTargets.FirstOrDefault()?.Id ?? Guid.Empty;
        set
        {
            if (!Set(ref _comparisonTargetId, value)) return;
            if (HasScanComparison && !ReferenceEquals(_mapReference, ComparisonTarget)) ClearSpatialMap();
            CommandManager.InvalidateRequerySuggested();
        }
    }
    public string ComparisonTolerance { get => _comparisonTolerance; set { if (Set(ref _comparisonTolerance, value)) SpatialParametersChanged(HasScanComparison); } }
    public string ComparisonRadius { get => _comparisonRadius; set { if (Set(ref _comparisonRadius, value)) SpatialParametersChanged(HasScanComparison); } }
    public string PlaneBand { get => _planeBand; set { if (Set(ref _planeBand, value)) SpatialParametersChanged(HasPlaneDeviation); } }

    public bool HasScanComparison => _scanComparison is not null;
    public bool HasPlaneDeviation => _planeDeviation is not null;
    public bool ShowSpatialMap
    {
        get => _showSpatialMap;
        set { if (Set(ref _showSpatialMap, value)) NotifySpatialVisibility(); }
    }
    public bool ReverseComparison
    {
        get => _reverseComparison;
        set { if (Set(ref _reverseComparison, value)) RefreshSpatialGeometry(); }
    }
    public bool SpatialMapVisible => ShowSpatialMap && SpatialGeometry is not null && IsOverview && Show3DWorkspace && !IsPicking && !HasEditPreview &&
        (HasScanComparison && IsProcessingSection && IsComparisonTool || HasPlaneDeviation && IsAnalysisSection && IsSurfaceAnalysis);
    public bool BaseSceneVisible => !SpatialMapVisible;
    public PointGeometry3D? SpatialGeometry { get; private set; }
    public string ToReferenceSummary => FormatComparison(_scanComparison?.ToReference);
    public string ToActiveSummary => FormatComparison(_scanComparison?.ToActive);
    public string PlaneDeviationSummary => _planeDeviation is { } plane
        ? InterfaceLanguage.Format("Точек: {0:N0} · покрытие сетки: {1:P0}", plane.PointCount, plane.Coverage) + "\n" +
          InterfaceLanguage.Format("Минимум: {0:+0.0;-0.0;0.0} мм · максимум: {1:+0.0;-0.0;0.0} мм · RMS: {2:0.0} мм",
            plane.Minimum * 1000, plane.Maximum * 1000, plane.RmsMeters * 1000) : "";
    public string PlaneDirectionSummary => _planeDeviation is { } plane
        ? InterfaceLanguage.Format("Положительное направление (X, Y, Z): {0:0.###}, {1:0.###}, {2:0.###}",
            plane.PositiveDirection.X, plane.PositiveDirection.Y, plane.PositiveDirection.Z) : "";
    public string PlaneScaleNegative => HasPlaneDeviation ? InterfaceLanguage.Format("{0:0.###} мм", -_mapUpper * 1000) : "";
    public string PlaneScalePositive => HasPlaneDeviation ? InterfaceLanguage.Format("+{0:0.###} мм", _mapUpper * 1000) : "";

    public AsyncRelayCommand CompareScansCommand { get; private set; } = null!;
    public AsyncRelayCommand MapPlaneCommand { get; private set; } = null!;

    private bool CanCompareScans => CanEditObject && ActiveScanObject is { IsVisible: true, PointCount: > 0 } && ComparisonTarget is { PointCount: > 0 } &&
        ScanDeviationAnalyzer.ValidDistances(Meters(ComparisonTolerance), Meters(ComparisonRadius));
    private bool CanMapPlane => CanEditObject && IsRoomMode && !StructureIsStale && ActiveScanObject is { IsVisible: true, PointCount: > 0 } &&
        SelectedStructureSurface is { Review: StructureReviewState.Confirmed, IsDraftSupport: false } && ScanDeviationAnalyzer.ValidPlaneBand(Meters(PlaneBand));

    private void InitializeSpatialAnalysisCommands()
    {
        CompareScansCommand = new(CompareScansAsync, () => CanCompareScans, ex => ReportError("Не удалось сравнить сканы", ex));
        MapPlaneCommand = new(MapPlaneAsync, () => CanMapPlane, ex => ReportError("Не удалось построить карту отклонений", ex));
        PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(IsOverview) or nameof(WorkspaceSection) or nameof(IsComparisonTool) or
                nameof(IsSurfaceAnalysis) or nameof(Show3DWorkspace) or nameof(IsPicking) or nameof(HasEditPreview)) NotifySpatialVisibility();
            if (args.PropertyName is nameof(SelectedStructureSurface) or nameof(StructureIsStale)) SyncSpatialResult();
        };
    }

    private async Task CompareScansAsync()
    {
        if (!CanCompareScans || ActiveScanObject is not { } active || ComparisonTarget is not { } reference) return;
        var tolerance = Meters(ComparisonTolerance);
        var radius = Meters(ComparisonRadius);
        EndInspection(); EndScreenSelection();
        var token = BeginOperation("Сравнение двух сканов");
        try
        {
            var progress = OperationProgress(token);
            var result = await Task.Run(() => ScanDeviationAnalyzer.Compare(active, reference, tolerance, radius, progress, token), token);
            token.ThrowIfCancellationRequested();
            if (_disposed || !IsAdministrator || !ReferenceEquals(active, ActiveScanObject) || !ReferenceEquals(reference, ComparisonTarget) ||
                tolerance != Meters(ComparisonTolerance) || radius != Meters(ComparisonRadius)) return;
            _scanComparison = result;
            _planeDeviation = null;
            _mapActive = active; _mapReference = reference; _mapPlane = null;
            _mapLower = tolerance; _mapUpper = radius;
            _reverseComparison = false;
            ShowSpatialMap = true;
            RefreshSpatialResult();
            Status = "Сравнение сканов готово";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { OperationCancelled(); }
        catch (Exception ex) { ReportError("Не удалось сравнить сканы", ex); }
        finally { EndOperation(); }
    }

    private async Task MapPlaneAsync()
    {
        if (!CanMapPlane || ActiveScanObject is not { } active || SelectedStructureSurface is not { } plane) return;
        var band = Meters(PlaneBand);
        EndInspection(); EndScreenSelection();
        var token = BeginOperation("Расчёт отклонений от плоскости");
        try
        {
            var progress = OperationProgress(token);
            var result = await Task.Run(() => ScanDeviationAnalyzer.MapPlane(active, plane, band, progress, token), token);
            token.ThrowIfCancellationRequested();
            if (_disposed || !IsAdministrator || StructureIsStale || !ReferenceEquals(active, ActiveScanObject) ||
                !ReferenceEquals(plane, SelectedStructureSurface) || band != Meters(PlaneBand)) return;
            _scanComparison = null;
            _planeDeviation = result;
            _mapActive = active; _mapReference = null; _mapPlane = plane;
            _mapLower = -band; _mapUpper = band;
            ShowSpatialMap = true;
            RefreshSpatialResult();
            Status = "Карта отклонений готова";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { OperationCancelled(); }
        catch (Exception ex) { ReportError("Не удалось построить карту отклонений", ex); }
        finally { EndOperation(); }
    }

    private void SyncSpatialResult()
    {
        if ((HasScanComparison || HasPlaneDeviation) && !ReferenceEquals(_mapActive, ActiveScanObject) ||
            HasScanComparison && !ReferenceEquals(_mapReference, ComparisonTarget) ||
            HasPlaneDeviation && (StructureIsStale || !ReferenceEquals(_mapPlane, SelectedStructureSurface))) ClearSpatialMap();
    }

    private void SpatialParametersChanged(bool affectsResult)
    {
        if (affectsResult) ClearSpatialMap();
        CommandManager.InvalidateRequerySuggested();
    }

    private void ClearSpatialMap()
    {
        _scanComparison = null; _planeDeviation = null;
        _mapActive = null; _mapReference = null; _mapPlane = null;
        ShowSpatialMap = false;
        RefreshSpatialResult();
    }

    private void RefreshSpatialResult()
    {
        Raise(nameof(HasScanComparison)); Raise(nameof(HasPlaneDeviation)); Raise(nameof(ReverseComparison));
        Raise(nameof(ToReferenceSummary)); Raise(nameof(ToActiveSummary));
        Raise(nameof(PlaneDeviationSummary)); Raise(nameof(PlaneDirectionSummary));
        Raise(nameof(PlaneScaleNegative)); Raise(nameof(PlaneScalePositive));
        RefreshSpatialGeometry();
    }

    private void RefreshSpatialGeometry()
    {
        var samples = _scanComparison is { } comparison
            ? (ReverseComparison ? comparison.ToActive : comparison.ToReference).Points : _planeDeviation?.Points;
        SpatialGeometry = null;
        if (samples is { Length: > 0 })
        {
            var positions = new Vector3Collection(samples.Length);
            var colors = new Color4Collection(samples.Length);
            foreach (var sample in samples)
            {
                positions.Add(sample.Position);
                colors.Add(DeviationColor(sample.DistanceMeters));
            }
            SpatialGeometry = new() { Positions = positions, Colors = colors };
        }
        Raise(nameof(SpatialGeometry));
        NotifySpatialVisibility();
    }

    private Color4 DeviationColor(double? value)
    {
        if (value is not { } distance) return new(.52f, .57f, .64f, 1);
        if (HasPlaneDeviation)
        {
            var weight = (float)Math.Clamp(Math.Abs(distance) / _mapUpper, 0, 1);
            var end = distance < 0 ? new Color4(.20f, .54f, 1f, 1) : new Color4(1f, .27f, .12f, 1);
            return Blend(new(.90f, .92f, .96f, 1), end, weight);
        }
        if (distance <= _mapLower) return new(.40f, .83f, .60f, 1);
        var ratio = (float)Math.Clamp((distance - _mapLower) / (_mapUpper - _mapLower), 0, 1);
        return Blend(new(1f, .78f, .27f, 1), new(1f, .25f, .17f, 1), ratio);
    }

    private static Color4 Blend(Color4 from, Color4 to, float weight) => new(
        from.Red + (to.Red - from.Red) * weight, from.Green + (to.Green - from.Green) * weight,
        from.Blue + (to.Blue - from.Blue) * weight, 1);

    private void NotifySpatialVisibility() { Raise(nameof(SpatialMapVisible)); Raise(nameof(BaseSceneVisible)); }

    private static string FormatComparison(DirectedScanComparison? result) => result is null ? "" :
        InterfaceLanguage.Format("В допуске: {0:N0} · выше допуска: {1:N0} · без соседа: {2:N0}",
            result.WithinTolerance, result.AboveTolerance, result.NoNeighbor) + "\n" +
        InterfaceLanguage.Format("В радиусе: {0:P0} · RMS: {1} мм", 1d - (double)result.NoNeighbor / result.Points.Length,
            result.RmsMeters is { } rms ? (rms * 1000).ToString("0.0", CultureInfo.CurrentCulture) : "—");

    private static double Meters(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out var value) ||
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) ? value / 1000 : double.NaN;
}
