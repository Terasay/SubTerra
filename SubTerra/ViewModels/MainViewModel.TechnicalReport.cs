using System.IO;
using System.Numerics;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SubTerra.Models;
using SubTerra.Rendering;
using SubTerra.Services;

namespace SubTerra.ViewModels;

public sealed partial class MainViewModel
{
    public bool CanExportTechnicalReport => IsImported && CanExport && !HasRecovery;

    public async Task ExportTechnicalReportAsync(string path, BitmapSource? viewport = null)
    {
        if (!CanExportTechnicalReport || _scanProject is not { } project) return;
        var token = BeginOperation("Подготовка технического отчёта");
        try
        {
            var report = CreateTechnicalReport(project, viewport, token);
            token.ThrowIfCancellationRequested();
            if (_disposed || !IsAdministrator || !ReferenceEquals(project, _scanProject)) return;
            await _storage.ExportTechnicalReportAsync(path, report, token);
            Status = "Технический отчёт экспортирован в PDF";
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { OperationCancelled(); }
        catch (Exception ex) { ReportError("Не удалось экспортировать технический отчёт", ex); }
        finally { EndOperation(); }
    }

    private TechnicalReport CreateTechnicalReport(ScanProject project, BitmapSource? viewport, CancellationToken token)
    {
        var room = CurrentRoomPlan;
        var floor = SavedRooms.FirstOrDefault(saved => saved.Id == SelectedRoomId)?.Floor;
        var visible = project.Objects.Where(scan => scan.IsVisible).ToArray();
        var overview = new List<string>
        {
            ReportLine($"Видимых сканов: {visible.Length} из {project.Objects.Length}. Точек в видимых сканах после очистки: {visible.Sum(scan => scan.PointCount):N0}."),
            "Координаты и габариты приведены в метрах в системе проекта. Вертикаль Z.",
            HasUnsavedChanges ? "Снимок включает несохранённые изменения рабочей сессии." : "Снимок текущей рабочей сессии."
        };
        if (project.Objects.Any(scan => scan.Source.Metadata.IsSynthetic)) overview.Add("В проекте есть синтетические данные.");
        if (room is { } activeRoom)
        {
            var name = string.IsNullOrWhiteSpace(floor) ? activeRoom.Name : $"{floor} / {activeRoom.Name}";
            overview.Add(ReportLine($"План: {name}. Площадь: {activeRoom.AreaSquareMeters:F2} м². Периметр: {activeRoom.PerimeterMeters:F2} м."));
            overview.Add(activeRoom.MinimumHeight is { } min && activeRoom.MaximumHeight is { } max
                ? ReportLine($"Высота: от {min:F2} до {max:F2} м.") : "Высота неизвестна. Потолок не подтверждён.");
        }
        else overview.Add(RoomIsStale ? "План комнаты устарел после изменения исходных данных или опорных поверхностей." : "В текущем проекте нет выбранного актуального плана комнаты.");

        var inputs = project.Objects.Select(scan => ReportLine(
            $"{scan.Name} / {scan.Source.Metadata.FileName}. Точек после очистки: {scan.PointCount:N0} из {scan.Source.Points.Length:N0}. {(scan.IsVisible ? "Виден" : "Скрыт")}.")).ToArray();
        var notes = new List<string>
        {
            "Точность на объекте нужно проверять независимыми контрольными замерами. Отчёт описывает проект и результаты его алгоритмов.",
            "Контуры построены по опорным поверхностям. Пропуски точек, неточное совмещение и плотность измерений влияют на площадь, габариты и отклонения."
        };
        if (room is not null && RoomPlanner.UsesDraftSupports(project.Structure, room))
            notes.Add("План черновой. Опоры выбраны по скану, размеры и проёмы требуют контрольного замера.");
        if (RoomIsStale || StructureIsStale || ObjectCandidatesAreStale || _sceneDocument?.IsStale == true)
            notes.Add("Отмеченные устаревшими планы и результаты анализа исключены из расчётной части отчёта.");
        var sections = new[]
        {
            new ReportSection("Исходные сканы", inputs),
            new ReportSection("Измерения и метки", ReportMeasurements()),
            new ReportSection("Предметы и разметка", ReportObjects()),
            new ReportSection("Геометрические отклонения", ReportDeviations()),
            new ReportSection("Ограничения", notes.ToArray())
        };

        byte[]? plan = null;
        if (room is not null)
        {
            token.ThrowIfCancellationRequested();
            using var png = new MemoryStream();
            RoomPlanPng.Write(png, room, floor,
                RoomPlanner.UsesDraftSupports(project.Structure, room) ? "ЧЕРНОВИК. Размеры и проёмы требуют контрольного замера." : null);
            plan = png.ToArray();
        }
        return new(SessionTitle, DateTimeOffset.Now, overview.ToArray(), sections, viewport is null ? null : ReportView(viewport), plan);
    }

    private string[] ReportMeasurements()
    {
        var result = new List<string>();
        if (_measurementStart is { } start && _measurementEnd is { } end)
        {
            var meters = Vector3.Distance(start.Position, end.Position);
            result.Add(ReportLine($"Текущее расстояние: {meters:F5} м ({meters * 1000:F2} мм)."));
            result.Add(ReportLine($"Первая точка XYZ: {start.X:F3}, {start.Y:F3}, {start.Z:F3} м. Вторая: {end.X:F3}, {end.Y:F3}, {end.Z:F3} м."));
        }
        foreach (var mark in UserAnnotations)
            result.Add(ReportLine($"{mark.Name}. XYZ: {mark.Point.X:F3}, {mark.Point.Y:F3}, {mark.Point.Z:F3} м."));
        if (result.Count == 0) result.Add("В проекте нет меток, и расстояние между двумя точками не задано.");
        return result.ToArray();
    }

    private string[] ReportObjects()
    {
        var result = new List<string>();
        if (ObjectCandidatesAreStale) result.Add("Результат поиска предметов устарел.");
        else if (_structureDocument?.Objects is { } objects)
            foreach (var item in objects.Where(item => item.Review != StructureReviewState.Rejected))
            {
                var size = item.Maximum - item.Minimum;
                result.Add(ReportLine($"{item.Label}. {size.X:F2} x {size.Y:F2} x {size.Z:F2} м. {item.StatusText}."));
            }
        if (_sceneDocument is { IsStale: true }) result.Add("Разметка сцены устарела.");
        else if (_sceneDocument is { } scene)
        {
            foreach (var group in scene.Regions.GroupBy(region => (region.EffectiveClass, Reviewed: region.ReviewedClass.HasValue)))
                result.Add(ReportLine(
                    $"{SceneRegion.Name(group.Key.EffectiveClass)}. Областей разметки: {group.Count()}. {(group.Key.Reviewed ? "Подтверждены или исправлены оператором" : "Предложены моделью")}."));
            result.Add("Области разметки могут объединять несколько предметов или делить один предмет на части.");
        }
        if (result.Count == 0) result.Add("Актуальных выделенных предметов и разметки нет.");
        return result.ToArray();
    }

    private string[] ReportDeviations()
    {
        if (_scanComparison is { } comparison)
            return [ReportLine($"Активный скан: {_mapActive?.Name}. Опорный скан: {_mapReference?.Name}. Допуск: {_mapLower * 1000:0.###} мм. Радиус: {_mapUpper * 1000:0.###} мм."),
                ComparisonLine("Активный к опорному", comparison.ToReference), ComparisonLine("Опорный к активному", comparison.ToActive),
                "Легенда карты. Зелёный: в допуске. Жёлтый и красный: выше допуска. Серый: без соседа.",
                "RMS рассчитан по точкам с найденными соседями. Точки без соседа могут соответствовать участкам с неполным покрытием."];
        if (_planeDeviation is { } plane)
            return [ReportLine($"Опорная поверхность: {_mapPlane?.Title}. Измеренный скан: {_mapActive?.Name}. Полоса: ±{_mapUpper * 1000:0.###} мм."),
                ReportLine($"Точек в контуре и полосе: {plane.PointCount:N0}. Покрытие проекции по сетке 64 x 64: {plane.Coverage:P0}."),
                ReportLine($"Минимум: {plane.Minimum * 1000:+0.0;-0.0;0.0} мм. Максимум: {plane.Maximum * 1000:+0.0;-0.0;0.0} мм. RMS: {plane.RmsMeters * 1000:F2} мм."),
                ReportLine($"Положительное направление XYZ: {Math.Round((double)plane.PositiveDirection.X, 3) + 0d:0.###}, {Math.Round((double)plane.PositiveDirection.Y, 3) + 0d:0.###}, {Math.Round((double)plane.PositiveDirection.Z, 3) + 0d:0.###}."),
                "Легенда карты. Синий: отрицательное отклонение. Белый: около нуля. Красный: положительное отклонение."];
        return ["В текущей сессии нет актуального сравнения или карты отклонений."];
    }

    private static string ComparisonLine(string name, DirectedScanComparison result)
    {
        var rms = result.RmsMeters is { } value ? ReportLine($"RMS: {value * 1000:F2} мм.") : "RMS недоступен.";
        return ReportLine($"{name}. В допуске: {result.WithinTolerance:N0}. Выше допуска: {result.AboveTolerance:N0}. Без соседа: {result.NoNeighbor:N0}. {rms}");
    }

    private static ReportPicture ReportView(BitmapSource viewport)
    {
        const int longestSide = 1600;
        var scale = (double)longestSide / Math.Max(viewport.PixelWidth, viewport.PixelHeight);
        if (scale < 1) viewport = new TransformedBitmap(viewport, new ScaleTransform(scale, scale));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(viewport));
        using var output = new MemoryStream();
        encoder.Save(output);
        return new(output.ToArray(), (double)viewport.PixelWidth / viewport.PixelHeight);
    }

    private static string ReportLine(FormattableString value) => value.ToString(TechnicalReportPdf.Culture);
}
