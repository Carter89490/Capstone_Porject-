using Microsoft.Data.Sqlite;

using Server.Data;

namespace Server.Ingest;

internal sealed record MergeCounts(int FilesFound, int Hashed, int Errors, int New, int Changed, int Deleted, int Unmonitored, int Unchanged);

internal sealed record MergeResult(long ScanId, bool AlreadyMerged, MergeCounts Counts);

internal sealed class OutOfOrderScanException(long latestStartedAt) : Exception("Out-of-order scan")
{
    public long LatestStartedAt { get; } = latestStartedAt;
}

/// <summary>
/// Merges one validated upload into a client's DB in a single transaction.
/// See docs/server-spec.md, "Merge rule" and "Repeated errors".
/// </summary>
internal static class Merger
{
    public static async Task<MergeResult> MergeAsync(SqliteConnection connection, ScanMetadata meta, IReadOnlyList<UploadRow> rows)
    {
        // Idempotent: the same scan arriving again returns the earlier result and changes nothing
        var existing = await connection.QueryAsync("SELECT * FROM Scans WHERE scanStartedAt = $s", ReadCounts, ("$s", meta.ScanStartedAt));
        if (existing.Count > 0)
        {
            return existing[0] with { AlreadyMerged = true };
        }

        // Ordered: an older scan must never overwrite newer data
        var latest = await connection.ScalarAsync("SELECT MAX(scanStartedAt) FROM Scans");
        if (latest is long latestStartedAt && meta.ScanStartedAt < latestStartedAt)
        {
            throw new OutOfOrderScanException(latestStartedAt);
        }

        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();

        // Counted from the snapshot, never trusted from the client
        var hashed = rows.Count(r => !HashCodes.IsError(r.Hash));
        var errors = rows.Count - hashed;
        var filesFound = hashed + rows.Count(r => HashCodes.IsError(r.Hash) && !HashCodes.IsFolderError(r.Hash));

        var scanId = await connection.LongAsync(tx,
            """
            INSERT INTO Scans (scanStartedAt, scanFinishedAt, receivedAt, foldersScanned, filesFound, hashedCount, errorCount,
                               newCount, changedCount, deletedCount, unmonitoredCount, unchangedCount)
            VALUES ($started, $finished, $now, $folders, $found, $hashed, $errors, 0, 0, 0, 0, 0) RETURNING scanId
            """,
            ("$started", meta.ScanStartedAt), ("$finished", meta.ScanFinishedAt), ("$now", Clock.UnixNow()),
            ("$folders", meta.FoldersScanned), ("$found", filesFound), ("$hashed", hashed), ("$errors", errors));

        // Current server state: path -> (Key, hash)
        var current = (await connection.QueryAsync(tx, "SELECT Key, filePath, hash FROM Data WHERE active = 1",
                r => (Key: r.GetInt64(0), Path: r.GetString(1), Hash: r.GetString(2))))
            .ToDictionary(x => x.Path, x => (x.Key, x.Hash), StringComparer.Ordinal);

        // Errors still going on after the previous scan: path -> (changeId, code)
        var openErrors = (await connection.QueryAsync(tx,
                "SELECT o.filePath, o.changeId, c.newHash FROM OpenErrors o JOIN Changes c ON c.changeId = o.changeId",
                r => (Path: r.GetString(0), ChangeId: r.GetInt64(1), Code: r.GetString(2))))
            .ToDictionary(x => x.Path, x => (x.ChangeId, x.Code), StringComparer.Ordinal);

        var unreadableFolders = new List<string>();
        var erroredNow = new HashSet<string>(StringComparer.Ordinal);
        int created = 0, changed = 0, deleted = 0, unmonitored = 0, unchanged = 0;

        foreach (var row in rows)
        {
            if (HashCodes.IsError(row.Hash))
            {
                // The client couldn't hash it. The last good row (if any) stays active:
                // we don't know the file changed or went away.
                current.Remove(row.FilePath);
                if (HashCodes.IsFolderError(row.Hash))
                {
                    unreadableFolders.Add(row.FilePath);
                }

                erroredNow.Add(row.FilePath);
                if (openErrors.TryGetValue(row.FilePath, out var open) && open.Code == row.Hash)
                {
                    // Same error as last scan: store nothing new, extend the open error
                    await connection.ExecuteAsync(tx,
                        "UPDATE Changes SET lastSeenScanId = $scan, seenCount = seenCount + 1 WHERE changeId = $c",
                        ("$scan", scanId), ("$c", open.ChangeId));
                }
                else
                {
                    // New or different error: store it once, always inactive
                    var errorKey = await InsertDataAsync(connection, tx, row, active: false);
                    var changeId = await InsertChangeAsync(connection, tx, scanId, "ERROR", row.FilePath, null, errorKey, null, row.Hash);
                    await connection.ExecuteAsync(tx, "UPDATE Changes SET lastSeenScanId = $scan, seenCount = 1 WHERE changeId = $c",
                        ("$scan", scanId), ("$c", changeId));
                    await connection.ExecuteAsync(tx,
                        "INSERT INTO OpenErrors (filePath, changeId) VALUES ($p, $c) ON CONFLICT (filePath) DO UPDATE SET changeId = excluded.changeId",
                        ("$p", row.FilePath), ("$c", changeId));
                }

                continue;
            }

            if (current.Remove(row.FilePath, out var old))
            {
                if (old.Hash == row.Hash)
                {
                    unchanged++;   // only the hash is compared; fileSize is informational
                    continue;
                }

                // Different hash: deactivate the old row first so the one-active-row index never sees two
                await connection.ExecuteAsync(tx, "UPDATE Data SET active = 0 WHERE Key = $k", ("$k", old.Key));
                var newKey = await InsertDataAsync(connection, tx, row, active: true);
                await InsertChangeAsync(connection, tx, scanId, "CHANGED", row.FilePath, old.Key, newKey, old.Hash, row.Hash);
                changed++;
            }
            else
            {
                // Not current on the server: a new file (including one that was deleted and came back)
                var newKey = await InsertDataAsync(connection, tx, row, active: true);
                await InsertChangeAsync(connection, tx, scanId, "NEW", row.FilePath, null, newKey, null, row.Hash);
                created++;
            }
        }

        // Current on the server but missing from the upload
        foreach (var (path, old) in current)
        {
            // Outside every root the client now monitors: its folder was removed from the config
            if (!meta.Agent.Directories.Any(root => path == root || HashCodes.IsUnder(path, root)))
            {
                await connection.ExecuteAsync(tx, "UPDATE Data SET active = 0 WHERE Key = $k", ("$k", old.Key));
                await InsertChangeAsync(connection, tx, scanId, "UNMONITORED", path, old.Key, null, old.Hash, null);
                unmonitored++;
                continue;
            }

            // Inside a folder the client couldn't open: unknown, not deleted
            if (unreadableFolders.Any(folder => HashCodes.IsUnder(path, folder)))
            {
                continue;
            }

            await connection.ExecuteAsync(tx, "UPDATE Data SET active = 0 WHERE Key = $k", ("$k", old.Key));
            await InsertChangeAsync(connection, tx, scanId, "DELETED", path, old.Key, null, old.Hash, null);
            deleted++;
        }

        // Errors that didn't come back this scan have ended; their ERROR change keeps its range
        foreach (var path in openErrors.Keys.Where(p => !erroredNow.Contains(p)))
        {
            await connection.ExecuteAsync(tx, "DELETE FROM OpenErrors WHERE filePath = $p", ("$p", path));
        }

        await connection.ExecuteAsync(tx,
            """
            UPDATE Scans SET newCount = $n, changedCount = $c, deletedCount = $d, unmonitoredCount = $m, unchangedCount = $u
            WHERE scanId = $scan
            """,
            ("$n", created), ("$c", changed), ("$d", deleted), ("$m", unmonitored), ("$u", unchanged), ("$scan", scanId));
        await tx.CommitAsync();

        return new MergeResult(scanId, false, new MergeCounts(filesFound, hashed, errors, created, changed, deleted, unmonitored, unchanged));
    }

    private static Task<long> InsertDataAsync(SqliteConnection connection, SqliteTransaction tx, UploadRow row, bool active) =>
        connection.LongAsync(tx,
            "INSERT INTO Data (fileSize, filePath, hash, hashDate, active) VALUES ($size, $path, $hash, $date, $active) RETURNING Key",
            ("$size", row.FileSize), ("$path", row.FilePath), ("$hash", row.Hash), ("$date", row.HashDate), ("$active", active ? 1 : 0));

    private static Task<long> InsertChangeAsync(SqliteConnection connection, SqliteTransaction tx, long scanId, string type, string path,
        long? oldKey, long? newKey, string? oldHash, string? newHash) =>
        connection.LongAsync(tx,
            """
            INSERT INTO Changes (scanId, changeType, filePath, oldKey, newKey, oldHash, newHash)
            VALUES ($scan, $type, $path, $oldKey, $newKey, $oldHash, $newHash) RETURNING changeId
            """,
            ("$scan", scanId), ("$type", type), ("$path", path), ("$oldKey", oldKey), ("$newKey", newKey), ("$oldHash", oldHash), ("$newHash", newHash));

    private static MergeResult ReadCounts(SqliteDataReader r) => new(
        r.Int64("scanId"), false,
        new MergeCounts((int)r.Int64("filesFound"), (int)r.Int64("hashedCount"), (int)r.Int64("errorCount"), (int)r.Int64("newCount"),
            (int)r.Int64("changedCount"), (int)r.Int64("deletedCount"), (int)r.Int64("unmonitoredCount"), (int)r.Int64("unchangedCount")));
}
