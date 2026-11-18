using System.Diagnostics;

namespace Client;

/// <summary>
/// Scans once at startup, then every scanIntervalMinutes measured from the start of each scan.
/// See docs/client-spec.md, "Schedule".
/// </summary>
internal static class ScanScheduler
{
    public static async Task RunAsync(ClientConfig config, FileLogger log, CancellationToken ct)
    {
        var interval = TimeSpan.FromMinutes(config.ScanIntervalMinutes);
        log.Info($"Client '{config.ClientId}' started. Scanning {string.Join(", ", config.Directories)} every {interval}.");
        using var api = new AgentApi(config.Api, log);

        while (!ct.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                await RunOnceAsync(config, api, log, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                // One failed run (disk full, DB error...) must not kill the schedule
                log.Error($"Scan run failed: {e}");
            }

            // If a scan took longer than the interval, the next one starts right away
            var wait = interval - Stopwatch.GetElapsedTime(started);
            if (wait > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(wait, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        log.Info("Client stopped.");
    }

    private static async Task RunOnceAsync(ClientConfig config, AgentApi api, FileLogger log, CancellationToken ct)
    {
        var scanStart = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dbPath = SnapshotRetention.SnapshotPath(config.OutputDir, config.ClientId, scanStart);
        log.Info($"Scan started: {dbPath}");

        ScanResult result;
        try
        {
            result = await Scanner.ScanAsync(config.Directories, dbPath, log, ct);
        }
        catch
        {
            // An incomplete snapshot must never be uploaded
            TryDeleteFile(dbPath, log);
            throw;
        }

        var scanFinished = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        log.Info($"Scan done: {result.HashedCount} hashed, {result.ErrorCount} recorded as errors, {result.FoldersScanned} folders.");

        // Only what the server can't work out from the snapshot (docs/api-contract.md)
        var metadata = new ScanMetadata(1, scanStart, scanFinished, result.FoldersScanned, new AgentInfo(
            AgentApi.ClientVersion, Environment.MachineName, System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            config.ScanIntervalMinutes, config.Directories));

        // A failed upload is never re-sent: the next scan uploads newer data
        if (!await api.UploadAsync(dbPath, metadata, ct))
        {
            log.Warn("Upload did not complete; the next scheduled scan will upload fresh data.");
        }

        SnapshotRetention.Prune(config.OutputDir, config.ClientId, log);
    }

    private static void TryDeleteFile(string path, FileLogger log)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Warn($"Could not delete incomplete snapshot {path} : {e.Message}");
        }
    }
}
