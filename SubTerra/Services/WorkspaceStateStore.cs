using System.IO;
using System.Text.Json;
using System.Security.Cryptography;
using SubTerra.Models;

namespace SubTerra.Services;

/// <summary>Small local preferences and an independent, atomic recovery copy.</summary>
public sealed class WorkspaceStateStore
{
    private readonly string _directory;
    private readonly SemaphoreSlim _settingsGate = new(1, 1);
    private readonly SemaphoreSlim _recoveryGate = new(1, 1);
    private bool _preservePreviousRecovery;
    private sealed record RecoveryInfo(string? OriginalPath, DateTimeOffset SavedUtc, string ArchiveHash);
    public string RecoveryPath => Path.Combine(_directory, "recovery.subterra");
    internal string PreviousRecoveryPath => Path.Combine(_directory, "recovery.previous.subterra");
    private string RecoveryMetadataPath => Path.Combine(_directory, "recovery.json");
    public bool HasRecovery => File.Exists(RecoveryPath) || File.Exists(PreviousRecoveryPath);
    public string PreferencesPath => Path.Combine(_directory, "workspace.json");
    public string PersonExamplesPath => Path.Combine(_directory, "person-examples-v1.json");
    public string PersonModelsPath => Path.Combine(_directory, "person-models.json");

    public WorkspaceStateStore(string? directory = null) => _directory = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Subterra");

    public WorkspacePreferences LoadPreferences()
    {
        try
        {
            if (!File.Exists(PreferencesPath) || new FileInfo(PreferencesPath).Length > 65_536) return new();
            return (JsonSerializer.Deserialize<WorkspacePreferences>(File.ReadAllText(PreferencesPath)) ?? new()).Normalize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return new(); }
    }

    public async Task SavePreferencesAsync(WorkspacePreferences preferences, CancellationToken cancellationToken = default)
    {
        await _settingsGate.WaitAsync(cancellationToken);
        try { await WriteJsonAsync(PreferencesPath, preferences.Normalize(), cancellationToken); }
        finally { _settingsGate.Release(); }
    }

    public async Task SaveRecoveryAsync(SessionStorage storage, ScanSession session, string? originalPath)
    {
        await _recoveryGate.WaitAsync();
        var pending = Path.Combine(_directory, $"recovery-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(_directory);
            await storage.SaveAsync(pending, session, session.ImportedScan is null ? session.Frames.Length : 1);
            await Task.Run(async () =>
            {
                var hash = RecoveryHash(pending);
                // After fallback, keep the usable previous copy while replacing the damaged latest copy.
                if (File.Exists(RecoveryPath))
                    File.Replace(pending, RecoveryPath, _preservePreviousRecovery ? null : PreviousRecoveryPath);
                else
                    File.Move(pending, RecoveryPath);
                _preservePreviousRecovery = false;
                await WriteJsonAsync(RecoveryMetadataPath, new RecoveryInfo(originalPath, DateTimeOffset.UtcNow, hash), CancellationToken.None);
            });
        }
        finally
        {
            try { File.Delete(pending); }
            finally { _recoveryGate.Release(); }
        }
    }

    internal async Task<(ScanSession Session, string? OriginalPath, bool UsedPrevious)> LoadRecoveryAsync(SessionStorage storage,
        CancellationToken token, IProgress<double>? progress)
    {
        await _recoveryGate.WaitAsync(token);
        try
        {
            Exception? failure = null;
            foreach (var path in new[] { RecoveryPath, PreviousRecoveryPath })
            {
                if (!File.Exists(path)) continue;
                try
                {
                    var session = await storage.LoadAsync(path, token, progress);
                    var usedPrevious = path == PreviousRecoveryPath;
                    var originalPath = usedPrevious ? null : await Task.Run(RecoveryOriginalPath, token);
                    token.ThrowIfCancellationRequested();
                    _preservePreviousRecovery = usedPrevious;
                    return (session, originalPath, usedPrevious);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
                {
                    failure ??= ex;
                }
            }
            token.ThrowIfCancellationRequested();
            throw new InvalidDataException("Не удалось прочитать ни одну копию восстановления. Можно открыть сохранённый проект.", failure);
        }
        finally { _recoveryGate.Release(); }
    }

    public string? RecoveryOriginalPath()
    {
        try
        {
            using var stream = File.OpenRead(RecoveryMetadataPath);
            if (stream.Length > 8192) return null;
            var info = JsonSerializer.Deserialize<RecoveryInfo>(stream);
            if (string.IsNullOrWhiteSpace(info?.OriginalPath) || info.OriginalPath.Length > 1024 || info.ArchiveHash != RecoveryHash(RecoveryPath)) return null;
            return Path.GetFullPath(info.OriginalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { return null; }
    }

    private static string RecoveryHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    public async Task ClearRecoveryAsync()
    {
        await _recoveryGate.WaitAsync();
        try
        {
            File.Delete(PreviousRecoveryPath);
            File.Delete(RecoveryPath);
            File.Delete(RecoveryMetadataPath);
            _preservePreviousRecovery = false;
        }
        finally { _recoveryGate.Release(); }
    }

    private static async Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(value), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
