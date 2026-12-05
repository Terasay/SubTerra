using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SubTerra.Services;

internal sealed class SceneAnalysisWorker
{
    private const int ErrorLimit = 1600;
    public int? ExitCode { get; private set; }
    public int? LastProgress { get; private set; }
    public string? Stage { get; private set; }
    public string StandardError { get; private set; } = "";
    public string? TerminationError { get; private set; }

    public async Task RunAsync(ProcessStartInfo start, TimeSpan timeout, IProgress<double>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        using var process = Process.Start(start) ?? throw new IOException("Не удалось запустить локальный анализ.");
        using var stdout = process.StandardOutput;
        using var stderr = process.StandardError;
        var completed = Task.WhenAll(process.WaitForExitAsync(deadline.Token),
            ReadProgressAsync(stdout, progress, deadline.Token), ReadErrorAsync(stderr, deadline.Token));
        try
        {
            // The deadline also covers pipe reads if another process still holds an inherited handle.
            await completed.WaitAsync(deadline.Token);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !token.IsCancellationRequested)
        {
            throw new TimeoutException("Истекло время работы локальной модели. Попробуйте проанализировать меньший участок сцены.");
        }
        finally
        {
            if (!process.HasExited) await StopAsync(process);
            if (process.HasExited) ExitCode = process.ExitCode;
        }

        if (ExitCode != 0)
            throw new InvalidOperationException($"Локальная модель завершилась с ошибкой (код {ExitCode}). Подробности в журнале Scene AI.");
    }

    private async Task StopAsync(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
            using var cleanupDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(cleanupDeadline.Token);
        }
        catch (InvalidOperationException) when (process.HasExited) { }
        catch (Exception ex) when (ex is Win32Exception or AggregateException or OperationCanceledException)
        {
            TerminationError = ex.GetType().Name;
        }
    }

    private async Task ReadProgressAsync(StreamReader reader, IProgress<double>? progress, CancellationToken token)
    {
        while (await reader.ReadLineAsync(token) is { } line)
        {
            if (line.StartsWith("PROGRESS ", StringComparison.Ordinal) && int.TryParse(line.AsSpan(9), out var value))
            {
                LastProgress = Math.Clamp(value, 10, 95);
                progress?.Report(LastProgress.Value);
            }
            else if (line is "STAGE load-model" or "STAGE prepare-scan" or "STAGE predict" or "STAGE write-result")
                Stage = line[6..];
        }
    }

    private async Task ReadErrorAsync(StreamReader reader, CancellationToken token)
    {
        var buffer = new char[ErrorLimit];
        var tail = new StringBuilder(ErrorLimit);
        try
        {
            while (true)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(), token);
                if (count == 0) break;
                tail.Remove(0, Math.Max(0, tail.Length + count - ErrorLimit));
                tail.Append(buffer, 0, count);
            }
        }
        finally { StandardError = tail.ToString(); }
    }
}
