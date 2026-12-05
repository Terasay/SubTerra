using System.Text;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using HelixToolkit.SharpDX;
using HelixToolkit.SharpDX.Utilities;
using Microsoft.Win32;
using SubTerra.Localization;
using SubTerra.Services;
using SubTerra.Navigation;
using HelixToolkit.Wpf.SharpDX;
using SubTerra.Simulation;
using SubTerra.ViewModels;
using SubTerra.Views;
using SubTerra.Rendering;
using static SubTerra.Localization.InterfaceLanguage;

namespace SubTerra;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel;
    private readonly AdminAccessService _access;
    private readonly WpfSessionInteraction _interaction;
    private bool _changingScenario;
    private bool _closeAllowed;
    private bool _checkingClose;
    private bool _handlingRenderFailure;
    private readonly WalkController _walk;
    private readonly DispatcherTimer _diagnosticsTimer;
    private readonly DispatcherTimer _interactionTimer;
    private readonly DispatcherTimer _autosaveTimer;
    private readonly FrameTiming _frameTiming = new();
    private readonly Process _process = Process.GetCurrentProcess();
    private bool _ready;
    private WindowState _previousWindowState;
    public IEffectsManager EffectsManager { get; }

    public MainWindow() : this(new AdminAccessService()) { }

    public MainWindow(AdminAccessService access, WorkspaceStateStore? workspaceStore = null)
    {
        _access = access;
        EffectsManager = new DefaultEffectsManager();
        _interaction = new WpfSessionInteraction(() => this);
        _viewModel = new MainViewModel(new SimulatedScanSource(), new SessionStorage(), access: _access, interaction: _interaction,
            workspaceStore: workspaceStore ?? new WorkspaceStateStore());
        InterfaceLanguage.Shared.Current = _viewModel.Language;
        InitializeComponent();
        DataContext = _viewModel;
        _walk = new WalkController(this, Viewport, _viewModel);
        _diagnosticsTimer = new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background,
            Diagnostics_Tick, Dispatcher);
        _diagnosticsTimer.Stop();
        _interactionTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background,
            (_, _) => _viewModel.SettleCameraInteraction(), Dispatcher);
        _autosaveTimer = new DispatcherTimer(TimeSpan.FromSeconds(20), DispatcherPriority.Background,
            async (_, _) => await _viewModel.AutoSaveAsync(), Dispatcher);
        _interactionTimer.Stop(); _autosaveTimer.Stop();
        Viewport.OnRendered += Viewport_OnRendered;
        InitializeScreenSelection();
        Viewport.PreviewMouseLeftButtonDown += InspectPoint_Click;
        _viewModel.Camera.Changed += Camera_Changed;
        Viewport.SizeChanged += (_, _) => _viewModel.SetViewportSize(Viewport.ActualWidth, Viewport.ActualHeight);
        Viewport.InputBindings.Clear();
        Viewport.InputBindings.Add(new MouseBinding(ViewportCommands.Rotate, new MouseGesture(MouseAction.LeftClick)));
        Viewport.InputBindings.Add(new MouseBinding(ViewportCommands.Pan, new MouseGesture(MouseAction.RightClick)));
        Viewport.InputBindings.Add(new MouseBinding(ViewportCommands.Pan, new MouseGesture(MouseAction.LeftClick, ModifierKeys.Shift)));
        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
        _viewModel.AdministratorAccessRequested += RequestAdminAccess;
        _viewModel.PersonModelExportRequested += ExportPersonModel;
    }
    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        if (_ready) return;
        _ready = true;
        _diagnosticsTimer.Start();
        _interactionTimer.Start(); _autosaveTimer.Start();
        UpdatePanelLayout();
    }
    private async void Demo_Click(object sender, RoutedEventArgs e) => await _viewModel.LoadDemoAsync();
    private void OpenMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }
    private void Language_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: UiLanguage language } item) return;
        InterfaceLanguage.Shared.Current = language;
        _viewModel.SetInterfaceLanguage(language);
        item.SetCurrentValue(MenuItem.IsCheckedProperty, true);
    }
    private void Diagnostics_Tick(object? sender, EventArgs e)
    {
        _process.Refresh();
        _viewModel.UpdateMemory(_process.PrivateMemorySize64);
        _viewModel.UpdateFrameTiming(_frameTiming.Snapshot(Stopwatch.GetTimestamp()));
    }
    private void Viewport_OnRendered(object? sender, EventArgs e) => _frameTiming.Frame(Stopwatch.GetTimestamp());
    private void Camera_Changed(object? sender, EventArgs e) => _viewModel.NotifyCameraInteraction();
    private void InspectPoint_Click(object sender, MouseButtonEventArgs e)
    {
        if (!_viewModel.IsPicking) return;
        var hit = Viewport.FindHits(e.GetPosition(Viewport)).FirstOrDefault(result => result.IsValid);
        if (hit is not null) _viewModel.SelectInspectionPoint(hit.PointHit);
        e.Handled = true;
    }
    private void PeopleResult_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Image image) return;
        var size = Math.Min(image.ActualWidth, image.ActualHeight);
        if (size <= 0) return;
        var point = e.GetPosition(image);
        _viewModel.SelectPersonAt((point.X - (image.ActualWidth - size) / 2) / size, (point.Y - (image.ActualHeight - size) / 2) / size);
        e.Handled = true;
    }
    private async void Start_Click(object sender, RoutedEventArgs e) => await _viewModel.StartAsync();
    private async void Scenario_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _changingScenario || _viewModel.IsBusy || ScenarioPicker.SelectedItem is not Models.ScenarioDefinition scenario ||
            scenario == _viewModel.SelectedScenario) return;
        _changingScenario = true;
        try { await _viewModel.LoadDemoAsync(scenario); }
        finally
        {
            ScenarioPicker.SetCurrentValue(System.Windows.Controls.Primitives.Selector.SelectedItemProperty, _viewModel.SelectedScenario);
            _changingScenario = false;
        }
    }
    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanInteract) return;
        var dialog = new OpenFileDialog { Title = Translate("Открыть проект или 3D-скан"), Filter = ScanImportWindow.ProjectOrScanFilter, CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) await OpenWorkspaceFileAsync(dialog.FileName);
    }

    private void Welcome_DragOver(object sender, DragEventArgs e)
    {
        bool canDrop = GetDroppedWorkspaceFile(e) is not null;
        ImportDropZone.Tag = canDrop ? "DragOver" : null;
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }
    private void Welcome_DragLeave(object sender, DragEventArgs e) => ImportDropZone.Tag = null;

    private async void Welcome_Drop(object sender, DragEventArgs e)
    {
        ImportDropZone.Tag = null;
        e.Handled = true;
        if (GetDroppedWorkspaceFile(e) is { } path) await OpenWorkspaceFileAsync(path);
    }
    private string? GetDroppedWorkspaceFile(DragEventArgs e)
    {
        if (!_viewModel.IsWelcomeVisible || !_viewModel.CanInteract || (e.AllowedEffects & DragDropEffects.Copy) == 0 ||
            e.Data.GetData(DataFormats.FileDrop, autoConvert: false) is not string[] { Length: 1 } paths) return null;
        var path = paths[0];
        return IsProjectFile(path) || ScanImportWindow.SupportsScanFile(path) ? path : null;
    }
    private static bool IsProjectFile(string path) => string.Equals(System.IO.Path.GetExtension(path), ".subterra", StringComparison.OrdinalIgnoreCase);
    private Task OpenWorkspaceFileAsync(string path) => IsProjectFile(path) ? _viewModel.OpenAsync(path) : ImportScanFileAsync(path);

    private async void Import_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanInteract) return;
        var dialog = new OpenFileDialog { Title = Translate("Новый проект из скана"), Filter = ScanImportWindow.ScanFilter, CheckFileExists = true };
        if (dialog.ShowDialog(this) == true) await ImportScanFileAsync(dialog.FileName);
    }
    private async Task ImportScanFileAsync(string path)
    {
        var options = new ScanImportWindow(path) { Owner = this };
        if (options.ShowDialog() == true) await _viewModel.ImportAsync(path, options.Options);
    }
    private async void Save_Click(object sender, RoutedEventArgs e)
    {
        await _viewModel.SaveCurrentAsync();
    }
    private async void SaveAs_Click(object sender, RoutedEventArgs e) => await _viewModel.SaveCurrentAsync(saveAs: true);
    private void ExportPersonModel(object? sender, EventArgs e)
    {
        if (!_viewModel.ExportPersonModelCommand.CanExecute(null)) return;
        var dialog = new SaveFileDialog
        {
            Title = Translate("Сохранить модель для передачи"), Filter = Translate("Модель людей SubTerra (*.json)") + "|*.json",
            DefaultExt = ".json", FileName = "person-models.shared.json"
        };
        if (dialog.ShowDialog(this) == true) _viewModel.ExportSelectedPersonModel(dialog.FileName);
    }
    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExport) return;
        _viewModel.Pause();
        var dialog = new SaveFileDialog { Title = Translate("Экспорт облака точек"), Filter = Translate("Облако точек PLY (*.ply)") + "|*.ply", DefaultExt = ".ply", FileName = "Subterra_scan" };
        if (dialog.ShowDialog(this) == true) await _viewModel.ExportAsync(dialog.FileName);
    }
    private async void ExportRoomPlan_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExportRoomPlan) return;
        var dialog = new SaveFileDialog
        {
            Title = Translate("Экспорт плана комнаты"), DefaultExt = ".png", FileName = "SubTerra-plan",
            Filter = Translate("Чертёж с размерами (*.png)") + "|*.png|" + Translate("Чертёж с проекцией скана (*.png)") + "|*.png"
        };
        if (dialog.ShowDialog(this) == true) await _viewModel.ExportRoomPlanAsync(dialog.FileName, includeScan: dialog.FilterIndex == 2);
    }
    private async void ExportTechnicalReport_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExportTechnicalReport) return;
        var dialog = new SaveFileDialog
        {
            Title = Translate("Экспорт технического отчёта"), DefaultExt = ".pdf", FileName = "SubTerra-report",
            Filter = Translate("Технический отчёт (*.pdf)") + "|*.pdf"
        };
        if (dialog.ShowDialog(this) != true) return;
        BitmapSource? viewport = null;
        if (Viewport.IsVisible && Viewport.ActualWidth > 1 && Viewport.ActualHeight > 1)
        {
            try { viewport = Viewport.RenderBitmap(); }
            catch (Exception ex) when (ex is InvalidOperationException or SharpDX.SharpDXException or System.IO.IOException)
            { Trace.TraceWarning("Technical report viewport: {0}", ex.GetType().Name); }
        }
        await _viewModel.ExportTechnicalReportAsync(dialog.FileName, viewport);
    }
    private async void ExportReconstruction_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExportReconstruction) return;
        var dialog = new SaveFileDialog { Title = Translate("Экспорт реконструкции · содержит достроенные поверхности"), Filter = Translate("Модель PLY (*.ply)") + "|*.ply", DefaultExt = ".ply", FileName = "Subterra_reconstruction" };
        if (dialog.ShowDialog(this) == true) await _viewModel.ExportReconstructionAsync(dialog.FileName);
    }
    private async void ExportTunnelMesh_Click(object sender, RoutedEventArgs e) => await ExportTunnelMeshAsync(false);
    private async void ExportTunnelCompletion_Click(object sender, RoutedEventArgs e) => await ExportTunnelMeshAsync(true);
    private async Task ExportTunnelMeshAsync(bool completionOnly)
    {
        if (!_viewModel.CanExportTunnelMesh) return;
        var dialog = new SaveFileDialog
        {
            Title = Translate(completionOnly ? "Экспорт достроенных участков тоннеля" : "Экспорт сетки тоннеля"),
            Filter = Translate("Модель PLY (*.ply)") + "|*.ply",
            DefaultExt = ".ply",
            FileName = completionOnly ? "tunnel-completion" : "tunnel-mesh"
        };
        if (dialog.ShowDialog(this) == true) await _viewModel.ExportTunnelMeshAsync(dialog.FileName, completionOnly);
    }
    private async void ExportTunnelLabels_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanExportTunnelLabels) return;
        var dialog = new SaveFileDialog { Title = Translate("Экспорт разметки тоннеля"), Filter = Translate("XYZ-разметка CSV (*.csv)") + "|*.csv", DefaultExt = ".csv", FileName = "tunnel-xyz-labels" };
        if (dialog.ShowDialog(this) == true) await _viewModel.ExportTunnelLabelsAsync(dialog.FileName);
    }
    private async void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel.IsTrainingPanelOpen)
        {
            if (e.Key == Key.Escape && !e.IsRepeat)
            {
                if (_viewModel.CanCancelOperation) _viewModel.CancelOperation();
                else _viewModel.CloseTrainingPanelCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }
        if (e.Key == Key.Escape && _viewModel.IsPeoplePreviewVisible && !_viewModel.IsSettingsOpen && !_viewModel.IsBusy && Keyboard.FocusedElement is not ComboBox { IsDropDownOpen: true })
        {
            _viewModel.ClosePeoplePreviewCommand.Execute(null); e.Handled = true; return;
        }
        if (e.Key == Key.Escape && _viewModel.IsSettingsOpen && !_viewModel.IsBusy)
        {
            _viewModel.IsSettingsOpen = false; e.Handled = true; return;
        }
        if (_viewModel.IsWelcomeVisible && e.Key is Key.Home or Key.Space) return;
        if (e.Key == Key.Escape && _viewModel.CanCancelOperation)
        {
            if (!e.IsRepeat) _viewModel.CancelOperation();
            e.Handled = true; return;
        }
        if (e.Key == Key.Escape && _viewModel.IsPicking)
        {
            _viewModel.EndInspection(); e.Handled = true; return;
        }
        if (e.Key == Key.Escape && (_viewModel.HasEditPreview || _viewModel.IsScreenSelecting))
        {
            if (_viewModel.HasEditPreview) _viewModel.CancelCleanPreview();
            else _viewModel.EndScreenSelection();
            ClearScreenStroke(); e.Handled = true; return;
        }
        // These shortcuts remain global, including while a slider or numeric field has focus.
        if (e.Key == Key.F11)
        {
            if (!e.IsRepeat) _viewModel.PresentationCommand.Execute(null);
            e.Handled = true; return;
        }
        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            if (!e.IsRepeat) SaveAs_Click(this, new());
            e.Handled = true; return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.S or Key.O)
        {
            if (!e.IsRepeat) { if (e.Key == Key.S) Save_Click(this, new()); else Open_Click(this, new()); }
            e.Handled = true; return;
        }
        if (e.Key == Key.Escape && _viewModel.IsPresentationMode && !_viewModel.IsNavigating)
        {
            if (!e.IsRepeat) _viewModel.IsPresentationMode = false;
            e.Handled = true; return;
        }
        if (_viewModel.IsWelcomeVisible) return;
        if (e.Key == Key.Escape && _viewModel.IsNavigating && Keyboard.FocusedElement is not ComboBox { IsDropDownOpen: true })
        {
            if (!e.IsRepeat) _viewModel.ReturnToOverview();
            e.Handled = true; return;
        }
        if (!_viewModel.MouseCaptured && (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase
            or PasswordBox or ComboBox or System.Windows.Controls.Primitives.RangeBase)) return;
        if (e.Key == Key.Escape && !_viewModel.IsBusy && (_viewModel.IsInspectorOpen || _viewModel.IsSidebarOpen))
        {
            if (_viewModel.IsInspectorOpen) _viewModel.IsInspectorOpen = false;
            else _viewModel.IsSidebarOpen = false;
            e.Handled = true; return;
        }
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control) && e.Key is Key.Z or Key.Y && _viewModel.IsImported)
        {
            e.Handled = true;
            if (!e.IsRepeat)
            {
                if (e.Key == Key.Y || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) await _viewModel.RedoProjectCommand.ExecuteAsync();
                else await _viewModel.UndoProjectCommand.ExecuteAsync();
            }
            return;
        }
        if (_viewModel.IsScreenSelecting && e.Key is Key.Home or Key.Space) { e.Handled = true; return; }
        if (_walk.HandleKeyDown(e)) { e.Handled = true; return; }
        if (e.Key == Key.Home) { if (!e.IsRepeat) _viewModel.Home(); e.Handled = true; }
        else if (e.Key == Key.Space && _viewModel.IsSimulation && _viewModel.IsAdministrator && _viewModel.CanInteract &&
            Keyboard.FocusedElement is not (System.Windows.Controls.Primitives.ButtonBase or MenuItem))
        {
            e.Handled = true;
            if (!e.IsRepeat) { if (_viewModel.IsRunning) _viewModel.Pause(); else await _viewModel.StartAsync(); }
        }
    }
    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.WorkspaceView)) UpdateWorkspaceViews();
        if (e.PropertyName == nameof(MainViewModel.IsScreenSelecting))
        {
            if (_viewModel.IsScreenSelecting) Viewport.Cursor = Cursors.Cross;
            else if (_drawingSelection || Viewport.Cursor == Cursors.Cross) { ClearScreenStroke(); Viewport.Cursor = Cursors.Arrow; }
        }
        if (e.PropertyName == nameof(MainViewModel.WalkTargetProgress))
        {
            _walk.PlaceAt(_viewModel.WalkTargetProgress);
            return;
        }
        if (e.PropertyName == nameof(MainViewModel.IsNavigating))
        {
            try { if (_viewModel.IsNavigating) _walk.Start(); else _walk.Stop(); }
            catch (Exception ex) { _viewModel.Home(); _viewModel.ReportError("Не удалось включить навигацию", ex); }
            return;
        }
        if (e.PropertyName is not (nameof(MainViewModel.IsPresentationMode) or nameof(MainViewModel.IsInspectorOpen) or nameof(MainViewModel.IsSidebarOpen))) return;
        UpdatePanelLayout();
        if (e.PropertyName != nameof(MainViewModel.IsPresentationMode)) return;
        if (_viewModel.IsPresentationMode) { _previousWindowState = WindowState; WindowState = WindowState.Maximized; }
        else WindowState = _previousWindowState;
    }
    private void Window_SizeChanged(object sender, SizeChangedEventArgs e) => UpdatePanelLayout();
    private void UpdatePanelLayout() => WorkspaceLayout.Apply(this, _viewModel, ActualWidth);
    private void UpdateWorkspaceViews() => UpdatePanelLayout();
    private void CloseInspector_Click(object sender, RoutedEventArgs e) => _viewModel.IsInspectorOpen = false;
    private void CloseSidebar_Click(object sender, RoutedEventArgs e) => _viewModel.IsSidebarOpen = false;
    private void Viewport_RenderExceptionOccurred(object? sender, RelayExceptionEventArgs e)
    {
        e.Handled = true;
        if (_handlingRenderFailure || Dispatcher.HasShutdownStarted) return;
        _handlingRenderFailure = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            try { if (IsLoaded) _viewModel.RecoverRenderFailure(e.Exception); }
            finally { _handlingRenderFailure = false; }
        }));
    }
    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) Maximize_Click(sender, e); else DragMove();
    }
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private async void Access_Click(object sender, RoutedEventArgs e)
    {
        if (!_viewModel.CanInteract) return;
        _viewModel.Pause();
        if (_viewModel.IsAdministrator) await _viewModel.LogoutAsync();
        else RequestAdminAccess(sender, e);
    }
    private void RequestAdminAccess(object? sender, EventArgs e)
    {
        if (!_viewModel.CanInteract || _viewModel.IsAdministrator) return;
        _viewModel.Pause();
        new AdminLoginWindow(_access) { Owner = this }.ShowDialog();
    }
    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_closeAllowed) return;
        e.Cancel = true;
        if (_checkingClose) return;
        _checkingClose = true;
        try
        {
            if (await _viewModel.RequestCloseAsync())
            {
                _closeAllowed = true;
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
        }
        finally { _checkingClose = false; }
    }
    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (ShellFrame is not null)
            ShellFrame.Padding = WindowState == WindowState.Maximized ? new Thickness(7) : new Thickness(0);
    }
    private void Window_Closed(object? sender, EventArgs e)
    {
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        _viewModel.AdministratorAccessRequested -= RequestAdminAccess;
        _viewModel.PersonModelExportRequested -= ExportPersonModel;
        _diagnosticsTimer.Stop();
        _interactionTimer.Stop(); _autosaveTimer.Stop();
        Viewport.OnRendered -= Viewport_OnRendered;
        Viewport.PreviewMouseLeftButtonDown -= InspectPoint_Click;
        _viewModel.Camera.Changed -= Camera_Changed;
        _process.Dispose();
        _walk.Dispose();
        _viewModel.Dispose();
        Viewport.Dispose();
        EffectsManager.Dispose();
    }
}
