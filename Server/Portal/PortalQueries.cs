using System.Text.Json;

using Microsoft.Data.Sqlite;

using Server.Data;
using Server.Ingest;

namespace Server.Portal;

internal sealed record Page<T>(IReadOnlyList<T> Items, int PageNumber, int PageSize, long TotalCount)
{
    public object ToJson() => new { items = Items, page = PageNumber, pageSize = PageSize, totalCount = TotalCount };
}

internal sealed record ScanItem(
    string ClientId, string DisplayName, long ScanId, long ScanStartedAt, long ScanFinishedAt, long DurationSeconds, long ReceivedAt,
    long FoldersScanned, long FilesFound, long Hashed, long Errors, long New, long Changed, long Deleted, long Unmonitored, long Unchanged);

internal sealed record ClientSummary(
    string ClientId, string DisplayName, string? Notes, string Status, string? Hostname, string? Os, string? ClientVersion,
    double? ScanIntervalMinutes, IReadOnlyList<string> Directories, long CreatedAt, long? EnrolledAt, long? FirstUploadAt,
    long? LastUploadAt, long CurrentFileCount, long TotalScans, ScanItem? LatestScan);

internal sealed record ChangeItem(
    string ChangeType, string FilePath, string? OldHash, string? NewHash, long? FirstScanId, long? LastSeenScanId, long? SeenCount, bool Ongoing);

internal sealed record TreeFolder(string Path, string Name, long FileCount, long FolderCount, bool NeedsAttention, string? Error);

internal sealed record TreeFile(string Path, string Name, long? FileSize, string? Hash, string Status);

internal sealed record TreeLevel(string? Path, IReadOnlyList<TreeFolder> Folders, IReadOnlyList<TreeFile> Files);

internal sealed record HistoryItem(
    long ScanId, long ScanStartedAt, string ChangeType, string? Hash, long? FileSize, long? HashDate, bool? Active, long? SeenCount, long? LastSeenAt);

internal sealed record FileDetail(
    string Path, string Name, long? FileSize, string? CurrentHash, string Status, long? FirstSeen, long? LastChanged, long? LastChecked,
    IReadOnlyList<HistoryItem> History);

internal sealed record TrendPoint(long ScanId, long ScanStartedAt, long Value);

internal sealed record TrendSeries(string ClientId, string DisplayName, IReadOnlyList<TrendPoint> Points);

/// <summary>
/// Read-only queries behind the portal data API and report export. Client DBs are opened
/// read-only. See docs/api-contract.md, "Portal data API".
/// </summary>
internal sealed class PortalQueries(IndexDb index, ClientDatabases databases)
{
    public static readonly IReadOnlyDictionary<string, string> TrendColumns = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["filesFound"] = "filesFound",
        ["hashed"] = "hashedCount",
        ["errors"] = "errorCount",
        ["new"] = "newCount",
        ["changed"] = "changedCount",
        ["deleted"] = "deletedCount",
        ["unmonitored"] = "unmonitoredCount",
        ["durationSeconds"] = "scanFinishedAt - scanStartedAt",
    };

    public static IReadOnlyList<string> Directories(ClientRow client) =>
        client.DirectoriesJson is null ? [] : JsonSerializer.Deserialize<List<string>>(client.DirectoriesJson) ?? [];

    // ---------------- Scans ----------------

    public async Task<Page<ScanItem>> GetScansAsync(string? clientId, long? from, long? to, int page, int pageSize)
    {
        var clients = clientId is null
            ? await index.ListClientsAsync()
            : [await index.GetClientAsync(clientId) ?? throw new KeyNotFoundException()];
        var rows = new List<ScanItem>();
        long total = 0;
        foreach (var client in clients)
        {
            await using var db = await databases.OpenReadOnlyAsync(client);
            if (db is null)
            {
                continue;
            }

            const string range = "($from IS NULL OR scanStartedAt >= $from) AND ($to IS NULL OR scanStartedAt <= $to)";
            total += await db.LongAsync($"SELECT COUNT(*) FROM Scans WHERE {range}", ("$from", from), ("$to", to));
            // Each client's newest page * pageSize rows are enough to build the merged page
            rows.AddRange(await db.QueryAsync($"SELECT * FROM Scans WHERE {range} ORDER BY scanStartedAt DESC LIMIT $n",
                r => ReadScan(r, client), ("$from", from), ("$to", to), ("$n", page * pageSize)));
        }

        var items = rows.OrderByDescending(s => s.ScanStartedAt).ThenBy(s => s.ClientId, StringComparer.Ordinal)
            .Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return new Page<ScanItem>(items, page, pageSize, total);
    }

    public async Task<object> GetSummaryAsync()
    {
        long found = 0, hashed = 0, errors = 0, created = 0, changed = 0, deleted = 0, unmonitored = 0;
        var clients = await index.ListClientsAsync();
        foreach (var client in clients)
        {
            var latest = await LatestScanAsync(client);
            if (latest is null)
            {
                continue;
            }

            found += latest.FilesFound;
            hashed += latest.Hashed;
            errors += latest.Errors;
            created += latest.New;
            changed += latest.Changed;
            deleted += latest.Deleted;
            unmonitored += latest.Unmonitored;
        }

        return new
        {
            clients = clients.Count,
            activeClients = clients.Count(c => c.Status == "active"),
            latest = new { filesFound = found, hashed, errors, @new = created, changed, deleted, unmonitored },
            unacknowledgedAlerts = await index.CountOpenAlertsAsync(),
        };
    }

    // ---------------- Clients ----------------

    public async Task<ClientSummary> GetClientAsync(ClientRow client, bool withLatest)
    {
        long fileCount = 0, totalScans = 0;
        ScanItem? latest = null;
        await using var db = await databases.OpenReadOnlyAsync(client);
        if (db is not null)
        {
            fileCount = await db.LongAsync("SELECT COUNT(*) FROM Data WHERE active = 1");
            totalScans = await db.LongAsync("SELECT COUNT(*) FROM Scans");
            if (withLatest)
            {
                latest = (await db.QueryAsync("SELECT * FROM Scans ORDER BY scanStartedAt DESC LIMIT 1", r => ReadScan(r, client))).FirstOrDefault();
            }
        }

        return new ClientSummary(client.ClientId, client.DisplayName, client.Notes, client.Status, client.Hostname, client.Os,
            client.ClientVersion, client.ScanIntervalMinutes, Directories(client), client.CreatedAt, client.EnrolledAt,
            client.FirstUploadAt, client.LastUploadAt, fileCount, totalScans, latest);
    }

    public async Task<Page<ChangeItem>> GetChangesAsync(ClientRow client, long scanId, string? type, int page, int pageSize)
    {
        await using var db = await databases.OpenReadOnlyAsync(client);
        if (db is null)
        {
            return new Page<ChangeItem>([], page, pageSize, 0);
        }

        // Changes made in this scan, plus errors that started earlier and were still going on in it.
        // Scans merge strictly in order and open errors are extended or closed every scan, so
        // "going on during scan S" is exactly scanId <= S <= lastSeenScanId.
        const string where = """
            ($type IS NULL OR changeType = $type)
            AND (scanId = $scan OR (changeType = 'ERROR' AND scanId < $scan AND lastSeenScanId >= $scan))
            """;
        var total = await db.LongAsync($"SELECT COUNT(*) FROM Changes WHERE {where}", ("$type", type), ("$scan", scanId));
        var items = await db.QueryAsync(
            $"""
            SELECT changeType, filePath, oldHash, newHash, scanId, lastSeenScanId, seenCount FROM Changes
            WHERE {where} ORDER BY filePath LIMIT $size OFFSET $offset
            """,
            r =>
            {
                var isError = r.String("changeType") == "ERROR";
                var first = r.Int64("scanId");
                return new ChangeItem(r.String("changeType"), r.String("filePath"), r.StringOrNull("oldHash"), r.StringOrNull("newHash"),
                    isError ? first : null, r.Int64OrNull("lastSeenScanId"), r.Int64OrNull("seenCount"), isError && first < scanId);
            },
            ("$type", type), ("$scan", scanId), ("$size", pageSize), ("$offset", (page - 1) * pageSize));
        return new Page<ChangeItem>(items, page, pageSize, total);
    }

    // ---------------- Tree ----------------

    /// <summary>One level of the folder tree; null if the path isn't under the client's roots.</summary>
    public async Task<TreeLevel?> GetTreeAsync(ClientRow client, string? path)
    {
        var roots = Directories(client);
        await using var db = await databases.OpenReadOnlyAsync(client);
        if (path is null)
        {
            var folders = new List<TreeFolder>();
            foreach (var root in roots)
            {
                var under = await LoadUnderAsync(db, root);
                var (files, folderCount, attention) = Summarize(under, root);
                folders.Add(new TreeFolder(root, root, files, folderCount, attention || under.SelfError is not null, under.SelfError));
            }

            return new TreeLevel(null, folders, []);
        }

        if (!roots.Any(r => path == r || HashCodes.IsUnder(path, r)))
        {
            return null;
        }

        var level = await LoadUnderAsync(db, path);
        var prefix = Prefix(path);
        var folderNames = new SortedSet<string>(StringComparer.Ordinal);
        var fileEntries = new SortedDictionary<string, TreeFile>(StringComparer.Ordinal);

        foreach (var p in level.Active.Keys.Concat(level.Badges.Keys))
        {
            var rest = p[prefix.Length..];
            var slash = rest.IndexOf('/', StringComparison.Ordinal);
            var isFolderError = level.Badges.TryGetValue(p, out var b) && HashCodes.IsFolderError(b.Status);
            if (slash >= 0 || isFolderError)
            {
                folderNames.Add(slash >= 0 ? rest[..slash] : rest);
                continue;
            }

            level.Active.TryGetValue(p, out var active);
            level.Badges.TryGetValue(p, out var badge);
            fileEntries[p] = new TreeFile(p, rest, active?.Size, active?.Hash ?? badge?.Hash, badge?.Status ?? "OK");
        }

        var subfolders = folderNames.Select(name =>
        {
            var folderPath = prefix + name;
            var under = level.Narrow(folderPath);
            var (files, folderCount, attention) = Summarize(under, folderPath);
            return new TreeFolder(folderPath, name, files, folderCount, attention || under.SelfError is not null, under.SelfError);
        }).ToList();
        return new TreeLevel(path, subfolders, fileEntries.Values.ToList());
    }

    private sealed record ActiveFile(long? Size, string Hash);

    private sealed record Badge(string Status, string? Hash);

    private sealed record Under(Dictionary<string, ActiveFile> Active, Dictionary<string, Badge> Badges, string? SelfError)
    {
        /// <summary>The subset at or under a subfolder, without querying again.</summary>
        public Under Narrow(string folder)
        {
            var prefix = Prefix(folder);
            Badges.TryGetValue(folder, out var self);
            return new Under(
                Active.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                Badges.Where(kv => kv.Key.StartsWith(prefix, StringComparison.Ordinal)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal),
                self is not null && HashCodes.IsFolderError(self.Status) ? self.Status : null);
        }
    }

    private static string Prefix(string folder) => folder.EndsWith('/') ? folder : folder + "/";

    // Active files under a folder, and the latest scan's badges: NEW / CHANGED / DELETED, plus open errors
    private static async Task<Under> LoadUnderAsync(SqliteConnection? db, string folder)
    {
        var active = new Dictionary<string, ActiveFile>(StringComparer.Ordinal);
        var badges = new Dictionary<string, Badge>(StringComparer.Ordinal);
        if (db is null)
        {
            return new Under(active, badges, null);
        }

        var like = SqliteExtensions.LikePrefix(Prefix(folder));
        foreach (var (p, size, hash) in await db.QueryAsync(
                     "SELECT filePath, fileSize, hash FROM Data WHERE active = 1 AND filePath LIKE $like ESCAPE '\\'",
                     r => (r.String("filePath"), r.Int64OrNull("fileSize"), r.String("hash")), ("$like", like)))
        {
            active[p] = new ActiveFile(size, hash);
        }

        var latest = await db.ScalarAsync("SELECT scanId FROM Scans ORDER BY scanStartedAt DESC LIMIT 1");
        string? selfError = null;
        foreach (var (p, type, hash) in await db.QueryAsync(
                     """
                     SELECT filePath, changeType, COALESCE(newHash, oldHash) AS hash FROM Changes
                     WHERE scanId = $latest AND changeType IN ('NEW', 'CHANGED', 'DELETED') AND filePath LIKE $like ESCAPE '\'
                     UNION ALL
                     SELECT o.filePath, 'ERROR', c.newHash FROM OpenErrors o JOIN Changes c ON c.changeId = o.changeId
                     WHERE o.filePath LIKE $like ESCAPE '\' OR o.filePath = $self
                     """,
                     r => (r.String("filePath"), r.String("changeType"), r.StringOrNull("hash")),
                     ("$latest", latest), ("$like", like), ("$self", folder)))
        {
            var status = type == "ERROR" ? hash! : type;
            if (p == folder)
            {
                selfError = HashCodes.IsFolderError(status) ? status : null;
                continue;
            }

            // An open error outranks a change badge for the same path
            if (type == "ERROR" || !badges.ContainsKey(p))
            {
                badges[p] = new Badge(status, type == "ERROR" ? null : hash);
            }
        }

        return new Under(active, badges, selfError);
    }

    private static (long Files, long Folders, bool Attention) Summarize(Under under, string folder)
    {
        var prefix = Prefix(folder);
        var direct = under.Active.Keys.Concat(under.Badges.Keys)
            .Select(p => p[prefix.Length..])
            .Where(rest => rest.Contains('/', StringComparison.Ordinal))
            .Select(rest => rest[..rest.IndexOf('/', StringComparison.Ordinal)])
            .Concat(under.Badges.Where(kv => HashCodes.IsFolderError(kv.Value.Status)).Select(kv => kv.Key[prefix.Length..])
                .Where(rest => !rest.Contains('/', StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .LongCount();
        return (under.Active.Count, direct, under.Badges.Count > 0);
    }

    // ---------------- Files ----------------

    public async Task<FileDetail?> GetFileAsync(ClientRow client, string path)
    {
        await using var db = await databases.OpenReadOnlyAsync(client);
        if (db is null)
        {
            return null;
        }

        var history = await db.QueryAsync(
            """
            SELECT s.scanId, s.scanStartedAt, c.changeType, COALESCE(c.newHash, c.oldHash) AS hash,
                   d.fileSize, d.hashDate, d.active, c.seenCount, l.scanStartedAt AS lastSeenAt
            FROM Changes c
            JOIN Scans s ON s.scanId = c.scanId
            LEFT JOIN Data d ON d.Key = COALESCE(c.newKey, c.oldKey)
            LEFT JOIN Scans l ON l.scanId = c.lastSeenScanId
            WHERE c.filePath = $p
            ORDER BY s.scanStartedAt, c.changeId
            """,
            r => new HistoryItem(r.Int64("scanId"), r.Int64("scanStartedAt"), r.String("changeType"), r.StringOrNull("hash"),
                r.Int64OrNull("fileSize"), r.Int64OrNull("hashDate"), r.Int64OrNull("active") is { } a ? a == 1 : null,
                r.Int64OrNull("seenCount"), r.Int64OrNull("lastSeenAt")),
            ("$p", path));
        if (history.Count == 0)
        {
            return null;
        }

        var current = (await db.QueryAsync("SELECT fileSize, hash FROM Data WHERE filePath = $p AND active = 1",
            r => new ActiveFile(r.Int64OrNull("fileSize"), r.String("hash")), ("$p", path))).FirstOrDefault();
        var openError = await db.ScalarAsync(
            "SELECT c.newHash FROM OpenErrors o JOIN Changes c ON c.changeId = o.changeId WHERE o.filePath = $p", ("$p", path)) as string;
        var latest = (await db.QueryAsync("SELECT scanId, scanStartedAt FROM Scans ORDER BY scanStartedAt DESC LIMIT 1",
            r => (Id: r.GetInt64(0), Started: r.GetInt64(1)))).First();
        var latestEvent = history.LastOrDefault(h => h.ScanId == latest.Id && h.ChangeType != "ERROR");
        var status = openError ?? latestEvent?.ChangeType ?? "OK";

        // Unchanged scans add no rows, so a current file was last checked by the latest scan,
        // unless a folder above it couldn't be read
        var underFolderError = (await db.QueryAsync(
                "SELECT c.newHash, o.filePath FROM OpenErrors o JOIN Changes c ON c.changeId = o.changeId WHERE c.newHash IN ('DIR_UNREADABLE', 'DIR_NOT_FOUND')",
                r => r.GetString(1)))
            .Any(folder => HashCodes.IsUnder(path, folder));
        long? lastChecked = (current is not null || openError is not null) && !underFolderError
            ? latest.Started
            : history[^1].LastSeenAt ?? history[^1].ScanStartedAt;

        return new FileDetail(path, path[(path.LastIndexOf('/') + 1)..], current?.Size ?? history.LastOrDefault(h => h.FileSize is not null)?.FileSize,
            current?.Hash, status,
            history.FirstOrDefault(h => h.ChangeType == "NEW")?.ScanStartedAt,
            history.LastOrDefault(h => h.ChangeType is "NEW" or "CHANGED")?.ScanStartedAt,
            lastChecked, history);
    }

    public async Task<Page<object>> GetFilesAsync(ClientRow client, string? pathPrefix, bool includeInactive, int page, int pageSize)
    {
        await using var db = await databases.OpenReadOnlyAsync(client);
        if (db is null)
        {
            return new Page<object>([], page, pageSize, 0);
        }

        const string where = "($all = 1 OR active = 1) AND ($like IS NULL OR filePath LIKE $like ESCAPE '\\')";
        var like = pathPrefix is null ? null : SqliteExtensions.LikePrefix(pathPrefix);
        var all = includeInactive ? 1 : 0;
        var total = await db.LongAsync($"SELECT COUNT(*) FROM Data WHERE {where}", ("$all", all), ("$like", like));
        var items = await db.QueryAsync(
            $"SELECT filePath, fileSize, hash, hashDate, active FROM Data WHERE {where} ORDER BY filePath, Key LIMIT $size OFFSET $offset",
            r => (object)new
            {
                filePath = r.String("filePath"),
                fileSize = r.Int64OrNull("fileSize"),
                hash = r.String("hash"),
                hashDate = r.Int64("hashDate"),
                active = r.Int64("active") == 1,
            },
            ("$all", all), ("$like", like), ("$size", pageSize), ("$offset", (page - 1) * pageSize));
        return new Page<object>(items, page, pageSize, total);
    }

    // ---------------- Trends ----------------

    public async Task<List<TrendSeries>> GetTrendsAsync(string measure, string? clientId, long? from, long? to)
    {
        // The column comes from this fixed map, never from user text
        var column = TrendColumns[measure];
        var clients = clientId is null
            ? await index.ListClientsAsync()
            : [await index.GetClientAsync(clientId) ?? throw new KeyNotFoundException()];
        var series = new List<TrendSeries>();
        foreach (var client in clients)
        {
            await using var db = await databases.OpenReadOnlyAsync(client);
            var points = db is null
                ? []
                : await db.QueryAsync(
                    $"""
                    SELECT scanId, scanStartedAt, {column} AS value FROM Scans
                    WHERE ($from IS NULL OR scanStartedAt >= $from) AND ($to IS NULL OR scanStartedAt <= $to)
                    ORDER BY scanStartedAt
                    """,
                    r => new TrendPoint(r.Int64("scanId"), r.Int64("scanStartedAt"), r.Int64("value")),
                    ("$from", from), ("$to", to));
            if (clientId is not null || points.Count > 0)
            {
                series.Add(new TrendSeries(client.ClientId, client.DisplayName, points));
            }
        }

        return series;
    }

    private async Task<ScanItem?> LatestScanAsync(ClientRow client)
    {
        await using var db = await databases.OpenReadOnlyAsync(client);
        return db is null
            ? null
            : (await db.QueryAsync("SELECT * FROM Scans ORDER BY scanStartedAt DESC LIMIT 1", r => ReadScan(r, client))).FirstOrDefault();
    }

    private static ScanItem ReadScan(SqliteDataReader r, ClientRow client)
    {
        var started = r.Int64("scanStartedAt");
        var finished = r.Int64("scanFinishedAt");
        return new ScanItem(client.ClientId, client.DisplayName, r.Int64("scanId"), started, finished, finished - started,
            r.Int64("receivedAt"), r.Int64("foldersScanned"), r.Int64("filesFound"), r.Int64("hashedCount"), r.Int64("errorCount"),
            r.Int64("newCount"), r.Int64("changedCount"), r.Int64("deletedCount"), r.Int64("unmonitoredCount"), r.Int64("unchangedCount"));
    }
}
