using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SubTerra.ViewModels;

namespace SubTerra.Views;

public partial class StructureAnalysisPanel : UserControl
{
    public StructureAnalysisPanel() => InitializeComponent();
    private async void ExportTraining_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel { CanExportSceneTraining: true } vm) return;
        var dialog = new SaveFileDialog
        {
            Title = "Сохранить проверенную разметку сцены",
            Filter = "Точки и учебные метки CSV (*.csv)|*.csv",
            DefaultExt = ".csv", FileName = "scene-training"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true) await vm.ExportSceneTrainingAsync(dialog.FileName);
    }
    private void Surface_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsVisible && DataContext is MainViewModel { IsAnalysisSection: true, SelectedStructureSurface: not null } vm)
            vm.Inspect("Поверхность");
    }
    private void Object_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsVisible && DataContext is MainViewModel { IsAnalysisSection: true, SelectedObjectCandidate: not null } vm)
            vm.Inspect("Предмет");
    }
}
