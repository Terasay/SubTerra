using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Win32;
using SubTerra.Models;
using SubTerra.Rendering;
using SubTerra.Services;
using SubTerra.Simulation;
using SubTerra.Navigation;

namespace SubTerra.Diagnostics;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length > 0 && args[0] == "--check-studio-export")
            {
                using var importCancellation = new CancellationTokenSource();
                ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; importCancellation.Cancel(); };
                Console.CancelKeyPress += cancel;
                try { return StudioExportCheck.RunAsync(args, importCancellation.Token).GetAwaiter().GetResult(); }
                finally { Console.CancelKeyPress -= cancel; }
            }
            if (args.Length == 2 && args[0] == "--stress-points")
                return RunImportedStress(int.Parse(args[1], CultureInfo.InvariantCulture));
            if (args.Length == 2 && args[0] == "--audit-tunnel")
                return AuditTunnel(args[1]);
            if (args.Length == 2 && args[0] == "--audit-glb")
                return AuditGlb(args[1]);
            if (args.Length == 3 && args[0] == "--prepare-indoor")
                return PrepareIndoor(args[1], args[2]);
            if (args.Length == 3 && args[0] == "--reconstruct-indoor")
                return ReconstructIndoor(args[1], args[2]);
            if (args.Length == 3 && args[0] is "--detect-people" or "--compare-people-thresholds")
                return DetectPeople(args[1], args[2], args[0] == "--compare-people-thresholds");
            var passes = 12;
            var output = Path.GetFullPath(Path.Combine("artifacts", "diagnostics"));
            for (var i = 0; i < args.Length; i++)
            {
                if (args[i] == "--passes" && i + 1 < args.Length) passes = int.Parse(args[++i], CultureInfo.InvariantCulture);
                else if (args[i] == "--output" && i + 1 < args.Length) output = Path.GetFullPath(args[++i]);
                else throw new ArgumentException("Параметры: --passes 12 --output <папка отчёта>, --stress-points <число точек> или --audit-tunnel <скан в метрах, Z вверх> (только консоль).");
            }
            if (passes is < 3 or > 100) throw new ArgumentOutOfRangeException(nameof(passes), "Число проходов: 3–100.");
            using var cancellation = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
            var clock = Stopwatch.StartNew();
            Console.WriteLine("Прогрев: 2 прохода; измеряются генерация и CPU-подготовка геометрии, без GPU.");
            RunPass(0, ScenarioDefinition.All[0], 360, cancellation.Token);
            RunPass(0, ScenarioDefinition.All[0], 1280, cancellation.Token);
            var initialMemory = CaptureMemory(collect: true);
            var results = new List<PassResult>();
            for (var pass = 1; pass <= passes; pass++)
            {
                cancellation.Token.ThrowIfCancellationRequested();
                var scene = ScenarioDefinition.All[(pass - 1) % ScenarioDefinition.All.Count];
                var result = RunPass(pass, scene, pass % 2 == 0 ? 1280 : 720, cancellation.Token);
                result = result with { MemoryAfterCollection = CaptureMemory(collect: true) };
                results.Add(result);
                Console.WriteLine(FormattableString.Invariant(
                    $"{pass:00}/{passes}: {scene.Id}, {result.PointCount:N0} точек, генерация {result.GenerationMs:F1} мс, облако p95 {result.LimitedCloud.P95Ms:F2} мс, managed после GC {result.MemoryAfterCollection.ManagedBytes / 1048576d:F1} МиБ"));
            }
            var report = new BenchmarkReport(DateTimeOffset.UtcNow, clock.Elapsed.TotalSeconds,
                RuntimeInformation.OSDescription, RuntimeInformation.FrameworkDescription, RuntimeInformation.ProcessArchitecture.ToString(),
                ReadCpuName(), Environment.ProcessorCount, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
                typeof(SceneGeometry).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration ?? "unknown",
                2, 60_000, initialMemory, results);
            Directory.CreateDirectory(output);
            File.WriteAllText(Path.Combine(output, "performance.json"), JsonSerializer.Serialize(report,
                new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(output, "performance.md"), ReportMarkdown.Build(report), new UTF8Encoding(false));
            Console.WriteLine($"Отчёт: {Path.Combine(output, "performance.md")}");
            return 0;
        }
        catch (OperationCanceledException) { Console.Error.WriteLine("Замер отменён."); return 2; }
        catch (Exception ex) { Console.Error.WriteLine(ex.Message); return 1; }
    }

    private static int AuditTunnel(string input)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var token = cancellation.Token; var clock = Stopwatch.StartNew();
        string FileHash() { using var stream = File.OpenRead(input); return Convert.ToHexString(SHA256.HashData(stream)); }
        var initialHash = FileHash();
        var scan = new ScanImporter().ImportAsync(input, new(ScanUnit.Meters, ScanUpAxis.Z), token).GetAwaiter().GetResult();
        var originalPoints = scan.Points.ToArray(); var originalColors = scan.Colors.ToArray();
        var project = ScanProject.FromSession(scan.ToSession()) with { AnalysisMode = ProjectAnalysisMode.Tunnel };
        var axis = TunnelRoutePlanner.SuggestAsync(project, token: token).GetAwaiter().GetResult();
        var root = TunnelAnalyzer.Create(axis);
        root = TunnelMeshBuilder.BuildAsync(project, root, new(CompletionGap: 0), token).GetAwaiter().GetResult();
        project = project with { Tunnel = root };
        var mesh = root.Reconstruction!;
        var collisionClock = Stopwatch.StartNew(); var surface = TunnelWalkSurface.Prepare(mesh, token); collisionClock.Stop();
        var places = 0; var furthest = 0f;
        foreach (var section in root.Sections)
        {
            token.ThrowIfCancellationRequested();
            if (!surface.TryCreate(section.Center.Position, section.Forward.Position, out var walker)) continue;
            places++;
            for (var i = 0; i < 60; i++) walker!.Move(1, 0, 1f / 60, false);
            furthest = Math.Max(furthest, walker!.DistanceTravelled);
        }
        var temporary = Directory.CreateTempSubdirectory("SubTerra-tunnel-audit-");
        try
        {
            var storage = new SessionStorage(); var session = Path.Combine(temporary.FullName, "scan.subterra");
            storage.SaveAsync(session, project.ToSession(), 1, token).GetAwaiter().GetResult();
            var restored = storage.LoadAsync(session, token).GetAwaiter().GetResult().Project!;
            if (!restored.Active!.Source.Points.SequenceEqual(originalPoints) || !restored.Active.Source.Colors.SequenceEqual(originalColors) ||
                !restored.Tunnel!.Reconstruction!.ObservedTriangles.SequenceEqual(mesh.ObservedTriangles) || restored.Tunnel.Reconstruction.IsStale)
                throw new InvalidDataException("Изменились исходные данные или производная сетка при сохранении.");
            var ply = Path.Combine(temporary.FullName, "mesh.ply"); var exported = TunnelMeshBuilder.Export(mesh);
            storage.ExportImportedPlyAsync(ply, exported, token).GetAwaiter().GetResult();
            var imported = new ScanImporter().ImportAsync(ply, new(ScanUnit.Meters, LocalOrigin: false), token).GetAwaiter().GetResult();
            if (!imported.Points.SequenceEqual(exported.Points) || !imported.Triangles.SequenceEqual(exported.Triangles))
                throw new InvalidDataException("Сетка изменилась при экспорте и повторном импорте PLY.");
            if (FileHash() != initialHash || !scan.Points.SequenceEqual(originalPoints) || !scan.Colors.SequenceEqual(originalColors))
                throw new InvalidDataException("Изменился исходный скан.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                SourceSha256 = initialHash, SourcePoints = scan.Points.Length, AxisNodes = axis.Length, Sections = root.Sections.Length,
                MeshTriangles = mesh.ObservedTriangles.Length / 3, CompletedTriangles = mesh.CompletedTriangles.Length / 3,
                WalkableSections = places, MaximumWalkedMeters = furthest, CollisionPreparationMilliseconds = collisionClock.Elapsed.TotalMilliseconds,
                SourceUnchanged = true, SessionRoundTrip = true, PlyRoundTrip = true, ElapsedSeconds = clock.Elapsed.TotalSeconds,
                Note = "CPU-проверка предложенной оси и производной модели. Независимые контрольные размеры и точность реальной геометрии не проверялись."
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(temporary.FullName));
            if (!string.Equals(parent, Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                !temporary.Name.StartsWith("SubTerra-tunnel-audit-", StringComparison.Ordinal)) throw new IOException("Неожиданный путь временной проверки.");
            Directory.Delete(temporary.FullName, true);
        }
        return 0;
    }

    private static int AuditGlb(string input)
    {
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var token = cancellation.Token; var clock = Stopwatch.StartNew();
        string FileHash() { using var stream = File.OpenRead(input); return Convert.ToHexString(SHA256.HashData(stream)); }
        var before = FileHash();
        var scan = new ScanImporter().ImportAsync(input, new(), token).GetAwaiter().GetResult();
        var appearance = scan.Appearance ?? throw new InvalidDataException("Ожидается GLB с материалами.");
        var view = ScanProjectView.PrepareAsync(ScanProject.FromSession(scan.ToSession()), token).GetAwaiter().GetResult();
        var temporary = Directory.CreateTempSubdirectory("SubTerra-glb-audit-");
        try
        {
            var storage = new SessionStorage(); var path = Path.Combine(temporary.FullName, "textures.subterra");
            storage.SaveAsync(path, scan.ToSession(), 1, token).GetAwaiter().GetResult();
            var restored = storage.LoadAsync(path, token).GetAwaiter().GetResult().ImportedScan!;
            if (restored.Appearance is null || !scan.Points.SequenceEqual(restored.Points) || !scan.Triangles.SequenceEqual(restored.Triangles) ||
                appearance.Textures.Length != restored.Appearance.Textures.Length || appearance.Textures.Where((t, i) => !t.Data.SequenceEqual(restored.Appearance.Textures[i].Data)).Any())
                throw new InvalidDataException("Изменились геометрия или оригинальные изображения после сохранения.");
            if (FileHash() != before) throw new InvalidDataException("Изменился исходный GLB.");
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Points = scan.Points.Length, Triangles = scan.Triangles.Length / 3,
                OriginalImages = appearance.Textures.Select(t => MeshTextureSampler.Inspect(t)).ToArray(),
                DisplayTexturePixels = view.Geometry!.DisplayTexturePixels, ReducedTextures = view.Geometry.ReducedTextureCount,
                SourceUnchanged = true, OriginalImagesRoundTrip = true, GeometryRoundTrip = true,
                ElapsedSeconds = clock.Elapsed.TotalSeconds
            }, new JsonSerializerOptions { WriteIndented = true }));
        }
        finally
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(temporary.FullName));
            if (!string.Equals(parent, Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) ||
                !temporary.Name.StartsWith("SubTerra-glb-audit-", StringComparison.Ordinal)) throw new IOException("Неожиданный путь временной проверки.");
            Directory.Delete(temporary.FullName, true);
        }
        return 0;
    }

    private static int PrepareIndoor(string input, string output)
    {
        if (!Path.GetExtension(output).Equals(".subterra", StringComparison.OrdinalIgnoreCase) || File.Exists(output) ||
            Path.GetFullPath(input).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Укажите новый выходной .subterra; существующие файлы не заменяются.");
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var token = cancellation.Token; var clock = Stopwatch.StartNew();
        var scan = new ScanImporter().ImportAsync(input, new(ScanUnit.Meters, ScanUpAxis.Z, LocalOrigin: false), token).GetAwaiter().GetResult();
        var project = ScanProject.FromSession(scan.ToSession());
        var result = new PlaneStructureAnalyzer().AnalyzeAsync(project, new(DistanceTolerance: .035, MaximumPlanes: 24,
            UseNeuralClasses: true), null, token).GetAwaiter().GetResult();
        var document = StructureProvenance.Create(project, result, token);
        var preview = IndoorSurfaceBuilder.Build(project, document, token);
        var storage = new SessionStorage();
        storage.SaveAsync(output, (project with { Structure = document }).ToSession(), 0, token).GetAwaiter().GetResult();
        var reopened = storage.LoadAsync(output, token).GetAwaiter().GetResult();
        if (reopened.Project?.Active?.Source is not { } restored || !restored.Points.SequenceEqual(scan.Points) || !restored.Colors.SequenceEqual(scan.Colors))
            throw new InvalidDataException("Изменились исходные измерения или RGB.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Output = Path.GetFullPath(output), InputUnit = "meters", UpAxis = "Z", Points = scan.Points.Length,
            Bounds = new { Minimum = scan.Bounds.Minimum.ToString(), Maximum = scan.Bounds.Maximum.ToString() },
            Model = document.Algorithm, PreviewTriangles = preview.Scan.Triangles.Length / 3, FloorTriangles = preview.FloorTriangles.Length / 3,
            Surfaces = result.Surfaces.Select(s => new { s.Id, s.KindText, s.AreaSquareMeters, s.RmsMeters, s.NeuralScore }),
            ElapsedSeconds = clock.Elapsed.TotalSeconds
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static int ReconstructIndoor(string input, string output)
    {
        if (!Path.GetExtension(output).Equals(".ply", StringComparison.OrdinalIgnoreCase) || File.Exists(output) ||
            Path.GetFullPath(input).Equals(Path.GetFullPath(output), StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Укажите новый выходной PLY; существующие файлы не заменяются.");
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var token = cancellation.Token; var clock = Stopwatch.StartNew();
        string HashSource() { using var file = File.OpenRead(input); return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)); }
        var sourceHash = HashSource();
        var scan = new ScanImporter().ImportAsync(input, new(ScanUnit.Meters, ScanUpAxis.Z, LocalOrigin: false), token).GetAwaiter().GetResult();
        var originalPoints = scan.Points.ToArray(); var originalColors = scan.Colors.ToArray();
        var project = ScanProject.FromSession(scan.ToSession());
        var result = new PlaneStructureAnalyzer().AnalyzeAsync(project, new(DistanceTolerance: .035, MaximumPlanes: 24,
            UseNeuralClasses: true), null, token).GetAwaiter().GetResult();
        var document = StructureProvenance.Create(project, result, token);
        var preview = RoomReconstructionBuilder.Build(project, document, new(), token);
        var exported = RoomReconstructionBuilder.ExportModel(preview, token);
        new SessionStorage().ExportImportedPlyAsync(output, exported, token).GetAwaiter().GetResult();
        var restored = new ScanImporter().ImportAsync(output, new(ScanUnit.Meters, ScanUpAxis.Z, LocalOrigin: false), token).GetAwaiter().GetResult();
        if (!scan.Points.SequenceEqual(originalPoints) || !scan.Colors.SequenceEqual(originalColors) || sourceHash != HashSource())
            throw new InvalidDataException("Изменились исходные измерения или файл.");
        if (!restored.Metadata.IsSynthetic || !restored.Points.SequenceEqual(exported.Points) || !restored.Colors.SequenceEqual(exported.Colors) || !restored.Triangles.SequenceEqual(exported.Triangles))
            throw new InvalidDataException("Реконструкция не прошла проверку повторного импорта.");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            Output = Path.GetFullPath(output), OriginalPoints = scan.Points.Length, SourceSha256 = sourceHash, OriginalUnchanged = true,
            ReconstructionTriangles = preview.Scan.Triangles.Length / 3, FloorTriangles = preview.FloorTriangles.Length / 3,
            preview.MeasuredCells, preview.FilledCells, preview.LeveledSurfaces, preview.SuppressedPoints, preview.SkippedHoleRegions,
            preview.HasRoomShell, preview.ReconstructedWindows,
            ObjectPoints = preview.RemainingPoints?.Points.Length ?? 0, ExportedPoints = exported.Points.Length,
            Hypothesis = true, ElapsedSeconds = clock.Elapsed.TotalSeconds, Scope = "Local CPU processing; no neural retraining or GPU benchmark"
        }, new JsonSerializerOptions { WriteIndented = true }));
        return 0;
    }

    private static int DetectPeople(string input, string directory, bool compareThresholds)
    {
        if (Directory.Exists(directory) || File.Exists(directory)) throw new ArgumentException("Выберите новую папку для проверки людей.");
        using var cancellation = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        var token = cancellation.Token; var clock = Stopwatch.StartNew();
        var session = Path.GetExtension(input).Equals(".subterra", StringComparison.OrdinalIgnoreCase)
            ? new SessionStorage().LoadAsync(input, token).GetAwaiter().GetResult()
            : new ScanImporter().ImportAsync(input, new(ScanUnit.Meters, ScanUpAxis.Z), token).GetAwaiter().GetResult().ToSession();
        var project = session.Project ?? ScanProject.FromSession(session);
        if (!project.Objects.Any(o => o.IsVisible && o.PointCount > 0 && o.Source.Colors.Length > 0))
            throw new InvalidDataException("Для поиска нужны видимые точки с исходным цветом RGB.");
        var structure = new PlaneStructureAnalyzer().AnalyzeAsync(project, new(), null, token).GetAwaiter().GetResult();
        var poses = PersonScanAnalyzer.RoomViews(structure.Surfaces);
        var threshold = compareThresholds ? PersonThresholdComparison.MinimumScore : PersonThresholdComparison.ReferenceScore;
        var result = new PersonScanAnalyzer().AnalyzeAsync(project, poses, structure.Surfaces, threshold, null, null, token).GetAwaiter().GetResult();
        Directory.CreateDirectory(directory);
        for (var i = 0; i < result.Views.Length; i++)
        {
            var view = result.Views[i];
            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(view.Size, view.Size, 96, 96, System.Windows.Media.PixelFormats.Rgb24, null, view.Rgb, view.Size * 3);
            var visual = new System.Windows.Media.DrawingVisual();
            using (var drawing = visual.RenderOpen())
            {
                drawing.DrawImage(bitmap, new System.Windows.Rect(0, 0, view.Size, view.Size));
                foreach (var finding in result.Findings.Where(f => f.ViewIndex == i))
                {
                    var box = finding.Box;
                    var color = compareThresholds && box.Score < PersonThresholdComparison.ReferenceScore
                        ? System.Windows.Media.Brushes.DeepSkyBlue : System.Windows.Media.Brushes.Orange;
                    drawing.DrawRectangle(null, new System.Windows.Media.Pen(color, 2), new(box.Left, box.Top, box.Right - box.Left, box.Bottom - box.Top));
                    var text = new System.Windows.Media.FormattedText($"#{finding.SpatialGroup?.ToString() ?? "?"} · {box.Score:P0}", CultureInfo.InvariantCulture, System.Windows.FlowDirection.LeftToRight,
                        new System.Windows.Media.Typeface("Segoe UI"), 12, color, 1);
                    drawing.DrawText(text, new(box.Left, Math.Max(0, box.Top - 18)));
                }
            }
            var rendered = new System.Windows.Media.Imaging.RenderTargetBitmap(view.Size, view.Size, 96, 96, System.Windows.Media.PixelFormats.Pbgra32); rendered.Render(visual);
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder(); encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rendered));
            using var stream = File.Create(Path.Combine(directory, $"people-view-{i + 1:00}.png")); encoder.Save(stream);
        }
        var groups = result.Findings.Select(f => f.SpatialGroup).Where(id => id.HasValue).Distinct().Count();
        var comparison = compareThresholds ? PersonThresholdComparison.Summarize(result.Findings) : [];
        var report = new { result.Model, Threshold = threshold, SpatialGroups = groups, Comparison = comparison, result.RejectedWallCandidates, result.RejectedChairCandidates,
            result.RejectedFurnitureGroups, result.RejectedDecorGroups, Findings = result.Findings,
            Views = result.Views.Select((v, i) => new { Index = i, v.Pose, v.Coverage }),
            ElapsedSeconds = clock.Elapsed.TotalSeconds, Scope = "Local RGB projections; per-view candidates, not unique people or measured accuracy" };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true, IncludeFields = true });
        File.WriteAllText(Path.Combine(directory, "people.json"), json);
        Console.WriteLine($"Views: {result.Views.Length}; boxes: {result.Findings.Length}; 3D groups: {groups}; elapsed: {clock.Elapsed.TotalSeconds:F2}s; output: {directory}");
        foreach (var choice in comparison) Console.WriteLine(choice.Label);
        return 0;
    }

    private static int RunImportedStress(int count)
    {
        if (count is < 1000 or > ImportedScan.MaximumPoints)
            throw new ArgumentOutOfRangeException(nameof(count), $"Число точек должно быть от 1000 до {ImportedScan.MaximumPoints:N0}.");
        var stem = Path.Combine(Path.GetTempPath(), $"subterra-stress-{Guid.NewGuid():N}");
        var scanPath = stem + ".ply"; var sessionPath = stem + ".subterra";
        using var cancellation = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; cancellation.Cancel(); };
        Console.CancelKeyPress += cancel;
        try
        {
            using (var stream = File.Create(scanPath))
            {
                stream.Write(Encoding.ASCII.GetBytes($"ply\nformat binary_little_endian 1.0\nelement vertex {count}\nproperty float x\nproperty float y\nproperty float z\nend_header\n"));
                using var writer = new BinaryWriter(stream);
                for (var i = 0; i < count; i++)
                {
                    if ((i & 4095) == 0) cancellation.Token.ThrowIfCancellationRequested();
                    var u = (i / 6 % 1000) / 999f; var v = (i / 6000 % 1000) / 999f;
                    var p = (i % 6) switch
                    {
                        0 => new System.Numerics.Vector3(u * 6, v * 5, 0), 1 => new(u * 6, v * 5, 3),
                        2 => new(0, u * 5, v * 3), 3 => new(6, u * 5, v * 3), 4 => new(u * 6, 0, v * 3), _ => new(u * 6, 5, v * 3)
                    };
                    writer.Write(p.X); writer.Write(p.Y); writer.Write(p.Z);
                }
            }
            var clock = Stopwatch.StartNew(); var allocated = GC.GetTotalAllocatedBytes(true);
            var scan = new ScanImporter().ImportAsync(scanPath, new(ScanUnit.Meters, LocalOrigin:false), cancellation.Token).GetAwaiter().GetResult();
            var importedMs = clock.Elapsed.TotalMilliseconds;
            var project = ScanProject.FromSession(scan.ToSession()); clock.Restart();
            var view = ScanProjectView.PrepareAsync(project, cancellation.Token).GetAwaiter().GetResult();
            var cloud = view.Geometry!.Cloud(60_000, null); var preparedMs = clock.Elapsed.TotalMilliseconds;
            if (cloud.Positions!.Count > 60_000) throw new InvalidOperationException("Нарушен лимит отображения.");
            clock.Restart(); var options = new StructureAnalysisOptions();
            var analysis = new PlaneStructureAnalyzer().AnalyzeAsync(project, options, null, cancellation.Token).GetAwaiter().GetResult();
            var analysisMs = clock.Elapsed.TotalMilliseconds;
            project = project with { Structure = StructureProvenance.Create(project, analysis, cancellation.Token) }; clock.Restart();
            var storage = new SessionStorage(); storage.SaveAsync(sessionPath, project.ToSession(), 1, cancellation.Token).GetAwaiter().GetResult();
            var savedMs = clock.Elapsed.TotalMilliseconds; clock.Restart();
            var restored = storage.LoadAsync(sessionPath, cancellation.Token).GetAwaiter().GetResult();
            var loadedMs = clock.Elapsed.TotalMilliseconds;
            if (restored.Project!.Active!.Source.Points.Length != count || restored.Project.Active.Source.Points[^1] != scan.Points[^1])
                throw new InvalidOperationException("После повторного открытия изменились исходные измерения.");
            using var process = Process.GetCurrentProcess(); process.Refresh();
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                Synthetic = true, Points = count, ImportMs = importedMs, ViewMs = preparedMs, AnalysisMs = analysisMs,
                SaveMs = savedMs, LoadMs = loadedMs, RenderedPoints = cloud.Positions.Count, AnalysisSamples = analysis.SampleCount,
                Planes = analysis.Surfaces.Length, AllocatedMiB = (GC.GetTotalAllocatedBytes(true) - allocated) / 1048576d,
                PrivateMiB = process.PrivateMemorySize64 / 1048576d, PeakWorkingSetMiB = process.PeakWorkingSet64 / 1048576d,
                Scope = "CPU and file I/O; no GPU or hardware accuracy measurement"
            }, new JsonSerializerOptions { WriteIndented = true }));
            GC.KeepAlive(view); GC.KeepAlive(restored); return 0;
        }
        finally
        {
            Console.CancelKeyPress -= cancel;
            if (File.Exists(scanPath)) File.Delete(scanPath);
            if (File.Exists(sessionPath)) File.Delete(sessionPath);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static PassResult RunPass(int pass, ScenarioDefinition scenario, int rays, CancellationToken cancellationToken)
    {
        var settings = new ScanSettings(20, rays, 180, StartProgress: pass % 4 == 0 && pass != 0 ? .35f : 0);
        var clock = Stopwatch.StartNew();
        var data = new SimulatedScanSource().GenerateAsync(scenario, settings, null, cancellationToken).GetAwaiter().GetResult();
        var generation = clock.Elapsed.TotalMilliseconds;
        clock.Restart();
        var geometry = new SceneGeometry(data.Scene!, data.Session);
        var preparation = clock.Elapsed.TotalMilliseconds;
        var count = 0;
        var prefixes = data.Session.Frames.Select(f => count += f.Points.Length).ToArray();
        var full = Measure(prefixes.Length, i => geometry.Cloud(prefixes[i], false, int.MaxValue), cancellationToken);
        var limited = Measure(prefixes.Length, i => geometry.Cloud(prefixes[i], false, 60_000), cancellationToken);
        var surface = Measure(prefixes.Length, i => geometry.SurfaceLayers(
            [new(settings.StartProgress, data.Session.Frames[i].Progress)], true), cancellationToken);
        var growing = new SceneGeometry(data.Scene!);
        var streaming = Measure(prefixes.Length, i =>
        {
            growing.AppendFrame(data.Session.Frames[i]);
            return growing.Cloud(prefixes[i], false, 60_000);
        }, cancellationToken);
        var displayed = geometry.Cloud(count, false, 60_000).Positions?.Count
            ?? throw new InvalidOperationException("Не создано облако для просмотра.");
        if (displayed > 60_000) throw new InvalidOperationException("Нарушен лимит просмотра.");
        using var process = Process.GetCurrentProcess();
        return new(pass, scenario.Id, rays, settings.StartProgress, count, displayed, generation, preparation,
            full, limited, surface, streaming, process.PeakWorkingSet64, new(0, 0, 0));
    }

    private static TimingSummary Measure(int count, Func<int, object> prepare, CancellationToken cancellationToken)
    {
        var timings = new double[count];
        var before = GC.GetTotalAllocatedBytes(precise: true);
        for (var i = 0; i < count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var start = Stopwatch.GetTimestamp();
            var result = prepare(i);
            timings[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            GC.KeepAlive(result);
        }
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Array.Sort(timings);
        return new(count, timings.Average(), timings[(int)Math.Ceiling(count * .95) - 1], timings[^1], allocated);
    }

    private static MemorySnapshot CaptureMemory(bool collect)
    {
        if (collect)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        using var process = Process.GetCurrentProcess();
        return new(GC.GetTotalMemory(false), process.PrivateMemorySize64, process.WorkingSet64);
    }

    private static string ReadCpuName()
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return key?.GetValue("ProcessorNameString")?.ToString()?.Trim() ?? "Не определён";
    }
}

internal sealed record MemorySnapshot(long ManagedBytes, long PrivateBytes, long WorkingSetBytes);
internal sealed record TimingSummary(int Frames, double MeanMs, double P95Ms, double MaximumMs, long AllocatedBytes);
internal sealed record PassResult(int Pass, string Scenario, int RaysPerFrame, float StartProgress, int PointCount,
    int DisplayedPoints, double GenerationMs, double ScenePreparationMs, TimingSummary FullCloud,
    TimingSummary LimitedCloud, TimingSummary Surface, TimingSummary StreamingCloud,
    long ProcessPeakWorkingSetBytes, MemorySnapshot MemoryAfterCollection);
internal sealed record BenchmarkReport(DateTimeOffset FinishedUtc, double ElapsedSeconds, string OperatingSystem,
    string Runtime, string Architecture, string Cpu, int LogicalProcessors, long GcAvailableMemoryBytes,
    string Configuration, int WarmupPasses, int PointLimit, MemorySnapshot InitialMemory, List<PassResult> Passes);
