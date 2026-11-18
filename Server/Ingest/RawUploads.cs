using System.Collections.Concurrent;
using System.Globalization;

namespace Server.Ingest;

/// <summary>One upload at a time per client (single server process).</summary>
internal sealed class ClientLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new(StringComparer.Ordinal);

    public SemaphoreSlim For(string clientId) => _locks.GetOrAdd(clientId, _ => new SemaphoreSlim(1, 1));
}

/// <summary>
/// Keeps the newest merged raw uploads per client (<c>&lt;uploadsDir&gt;/&lt;clientId&gt;/scan_&lt;scanStartedAt&gt;.db</c>),
/// like the client's snapshot retention. See docs/server-spec.md, "Upload handling".
/// </summary>
internal static class RawUploads
{
    public static void Keep(string uploadsDir, string clientId, long scanStartedAt, string tempPath, int toKeep, ILogger log)
    {
        var dir = Path.Combine(uploadsDir, clientId);
        Directory.CreateDirectory(dir);
        File.Move(tempPath, Path.Combine(dir, $"scan_{scanStartedAt}.db"), overwrite: true);

        var files = new List<(long Started, string Path)>();
        foreach (var path in Directory.EnumerateFiles(dir, "scan_*.db"))
        {
            var name = Path.GetFileNameWithoutExtension(path);
            if (long.TryParse(name.AsSpan("scan_".Length), NumberStyles.None, CultureInfo.InvariantCulture, out var started))
            {
                files.Add((started, path));
            }
        }

        foreach (var (_, path) in files.OrderByDescending(f => f.Started).Skip(toKeep))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Never fails the upload
                log.LogWarning("Could not delete old raw upload {Path}: {Message}", path, e.Message);
            }
        }
    }
}
