using System.Globalization;
using System.IO;
using System.Windows;
using SubTerra.Models;
using SubTerra.Services;
using static SubTerra.Localization.InterfaceLanguage;

namespace SubTerra.Views;

public partial class ScanImportWindow : Window
{
    private const string ScanPatterns = "*.glb;*.ply;*.asc;*.xyz;*.txt";
    internal static string ScanFilter =>
        $"{Translate("3D-сканы и модели")}|{ScanPatterns}|{Translate("Модель GLB с текстурами")}|*.glb|" +
        $"{Translate("Сканы PLY / ASC / XYZ / TXT")}|*.ply;*.asc;*.xyz;*.txt";
    internal static string ProjectOrScanFilter =>
        $"{Translate("Проекты и 3D-сканы")}|*.subterra;{ScanPatterns}|{Translate("Проект SubTerra")}|*.subterra|{ScanFilter}";
    private static readonly HashSet<string> ScanExtensions = new(ScanPatterns.Split(';').Select(pattern => pattern[1..]), StringComparer.OrdinalIgnoreCase);

    internal static bool SupportsScanFile(string path) => Path.GetExtension(path) is { } extension && ScanExtensions.Contains(extension);

    public ScanImportOptions Options => new((ScanUnit)Units.SelectedIndex, (ScanUpAxis)UpAxis.SelectedIndex,
        LocalOrigin.IsChecked == true, (TextPointLayout)Columns.SelectedIndex);
    public ScanImportWindow(string path, bool addToProject = false)
    {
        InitializeComponent();
        Title = Translate(addToProject ? "Добавить скан в проект" : "Новый проект из скана");
        ImportButton.Content = Translate(addToProject ? "Добавить в проект" : "Создать проект");
        FileLabel.Text = Path.GetFileName(path);
        FileLabel.ToolTip = path;
        var glb = Path.GetExtension(path).Equals(".glb", StringComparison.OrdinalIgnoreCase);
        TextOptions.Visibility = glb || Path.GetExtension(path).Equals(".ply", StringComparison.OrdinalIgnoreCase) ? Visibility.Collapsed : Visibility.Visible;
        if (glb)
        {
            Units.SelectedIndex = (int)ScanUnit.Meters; UpAxis.SelectedIndex = (int)ScanUpAxis.Y;
            Units.IsEnabled = UpAxis.IsEnabled = false;
            CoordinateOptions.Visibility = Visibility.Collapsed;
            FormatSummary.Visibility = Visibility.Visible;
            LimitsHint.Text = Translate("Статические сетки до 20 млн вершин и 5 млн треугольников со встроенными PNG/JPEG. Для импорта нужен GLB без Draco-сжатия.");
            MinHeight = 360;
            Height = 390;
        }
        else
        {
            if (TextOptions.Visibility == Visibility.Collapsed) Height = 450;
            try
            {
                using var stream = File.OpenRead(path);
                if (TextOptions.Visibility == Visibility.Visible) PreviewText(stream, Path.GetExtension(path).Equals(".asc", StringComparison.OrdinalIgnoreCase));
                else ApplyPlyPreset(stream);
            }
            // File errors are reported by the importer, which opens the file again on confirmation.
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private void ApplyPlyPreset(Stream stream)
    {
        var bytes = new byte[65536]; // Maximum header accepted by the PLY reader.
        var count = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        var lines = System.Text.Encoding.ASCII.GetString(bytes, 0, count).Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line == "end_header") break;
            if (line is "comment Created with Scaniverse - https://scaniverse.com" or
                "comment Subterra scan; units meters; Z up; local coordinates" or "comment Subterra scan; units meters; Z up")
            {
                Units.SelectedIndex = (int)ScanUnit.Meters;
                break;
            }
        }
    }

    private void PreviewText(Stream stream, bool isAsc)
    {
        // Inspect only the prefix even if an export starts with a large block of comments.
        using var reader = new StreamReader(stream);
        var buffer = new char[16 * 1024];
        var count = reader.ReadBlock(buffer, 0, buffer.Length);
        var prefix = new string(buffer, 0, count);
        if (count == buffer.Length && reader.Peek() != -1)
            prefix = prefix[..(prefix.LastIndexOf('\n') + 1)];
        foreach (var line in prefix.Split('\n'))
        {
            var fields = ScanImporter.TextFields(line);
            if (fields is null) continue;
            if (isAsc && LooksLikeNormalRgb(fields)) Columns.SelectedIndex = (int)TextPointLayout.XyzNormalRgb;
            SampleRow.Text = Format("Первая строка данных ({0} ст.): {1}", fields.Length, line.Trim());
            SampleRow.ToolTip = SampleRow.Text;
            void UpdatePreview()
            {
                try
                {
                    var point = ScanImporter.ParseTextPoint(line, Options.TextLayout);
                    SampleInterpretation.Text = point.Color is { } color ? Format("Цвет первой точки: #{0:X6}.", color) :
                        Translate(fields.Length > 3 ? "Будут прочитаны только XYZ. Чтобы сохранить RGB, выберите соответствующие столбцы." :
                            "Будут прочитаны координаты XYZ.");
                    ImportButton.IsEnabled = true;
                }
                catch (Exception ex) when (ex is InvalidDataException or FormatException or OverflowException)
                {
                    SampleInterpretation.Text = Format("Первая точка: {0}", Translate(ex.Message));
                    ImportButton.IsEnabled = false;
                }
            }
            Columns.SelectionChanged += (_, _) => UpdatePreview();
            UpdatePreview();
            break;
        }
    }

    private static bool LooksLikeNormalRgb(string[] fields)
    {
        if (fields.Length != 9) return false;
        var normalSquared = 0d;
        for (var i = 3; i < fields.Length; i++)
        {
            if (!double.TryParse(fields[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value)) return false;
            if (i < 6) normalSquared += value * value;
            else if (value is < 0 or > 1) return false;
        }
        return normalSquared is >= .9 and <= 1.1;
    }

    private void Import_Click(object sender, RoutedEventArgs e) => DialogResult = true;
}
