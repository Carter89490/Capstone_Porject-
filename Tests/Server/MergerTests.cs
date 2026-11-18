using Microsoft.Data.Sqlite;

using Server.Data;
using Server.Ingest;
using Server.Portal;

using Tests.Client;

namespace Tests.Server;

public class MergerTests : IDisposable
{
    private const string Root = "c:/watch";
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);
    private static readonly string HashC = new('c', 64);

    private readonly TempDir _temp = new();
    private readonly ClientDatabases _databases;
    private readonly ClientRow _client = new("pc", "PC", null, "active", 0, "admin", 0, "pc.db", null, null, null, null, null, null, null, null);
    private long _clock = 1000;

    public MergerTests() => _databases = new ClientDatabases(_temp.Path);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    [Fact]
    public async Task ReportsNewChangedDeletedAndUnchanged()
    {
        var first = await MergeAsync(Row("a.txt", HashA), Row("b.txt", HashB));
        Assert.Equal(new MergeCounts(2, 2, 0, 2, 0, 0, 0, 0), first.Counts);

        var second = await MergeAsync(Row("a.txt", HashC), Row("c.txt", HashA));
        Assert.Equal(new MergeCounts(2, 2, 0, New: 1, Changed: 1, Deleted: 1, Unmonitored: 0, Unchanged: 0), second.Counts);

        var third = await MergeAsync(Row("a.txt", HashC), Row("c.txt", HashA));
        Assert.Equal(2, third.Counts.Unchanged);

        // History is kept: the old hash of a.txt and the deleted b.txt are inactive rows
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM Data WHERE filePath = 'c:/watch/a.txt' AND active = 0"));
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM Data WHERE filePath = 'c:/watch/b.txt' AND active = 0"));
        Assert.Equal(2, await CountAsync("SELECT COUNT(*) FROM Data WHERE active = 1"));
    }

    [Fact]
    public async Task SameScanTwiceIsIdempotent()
    {
        var meta = Meta(5000, [Root]);
        var first = await MergeAsync(meta, Row("a.txt", HashA));
        var again = await MergeAsync(meta, Row("a.txt", HashB));

        Assert.True(again.AlreadyMerged);
        Assert.Equal(first.ScanId, again.ScanId);
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM Data"));
    }

    [Fact]
    public async Task OlderScanIsRejected()
    {
        await MergeAsync(Meta(5000, [Root]), Row("a.txt", HashA));

        var e = await Assert.ThrowsAsync<OutOfOrderScanException>(() => MergeAsync(Meta(4000, [Root]), Row("a.txt", HashB)));
        Assert.Equal(5000, e.LatestStartedAt);
    }

    [Fact]
    public async Task RemovedFolderIsNoLongerMonitoredNotDeleted()
    {
        await MergeAsync(Meta(1, ["c:/watch", "c:/other"]), Row("a.txt", HashA), new UploadRow("c:/other/x.txt", 1, HashB, 1));

        var result = await MergeAsync(Meta(2, ["c:/watch"]), Row("a.txt", HashA));

        Assert.Equal(1, result.Counts.Unmonitored);
        Assert.Equal(0, result.Counts.Deleted);
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM Changes WHERE changeType = 'UNMONITORED' AND filePath = 'c:/other/x.txt'"));
    }

    [Fact]
    public async Task UnreadableFolderKeepsItsFilesActive()
    {
        await MergeAsync(Row("hr/pay.xlsx", HashA), Row("a.txt", HashB));

        var result = await MergeAsync(Row("hr", HashCodes.DirUnreadable, size: null), Row("a.txt", HashB));

        Assert.Equal(0, result.Counts.Deleted);
        Assert.Equal(1, result.Counts.Errors);
        Assert.Equal(1, result.Counts.FilesFound);   // folder errors aren't files
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM Data WHERE filePath = 'c:/watch/hr/pay.xlsx' AND active = 1"));
    }

    [Fact]
    public async Task RepeatedErrorIsStoredOnceAndCounted()
    {
        await MergeAsync(Row("a.txt", HashA));
        var s2 = await MergeAsync(Row("a.txt", "LOCKED"));
        await MergeAsync(Row("a.txt", "LOCKED"));
        var s4 = await MergeAsync(Row("a.txt", "LOCKED"));

        // One error row and one ERROR change for three scans; the last good hash stays active
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM Data WHERE hash = 'LOCKED'"));
        Assert.Equal(3, await CountAsync("SELECT seenCount FROM Changes WHERE changeType = 'ERROR'"));
        Assert.Equal(1, await CountAsync("SELECT COUNT(*) FROM Data WHERE hash = $h AND active = 1", HashA));
        Assert.Equal(1, s4.Counts.Errors);   // per-scan totals still count every error

        // The error shows as ongoing in a later scan's failures
        var queries = new PortalQueries(new IndexDb(Path.Combine(_temp.Path, "index.db")), _databases);
        var failures = await queries.GetChangesAsync(_client, s4.ScanId, "ERROR", 1, 100);
        var failure = Assert.Single(failures.Items);
        Assert.True(failure.Ongoing);
        Assert.Equal(s2.ScanId, failure.FirstScanId);

        // A different error starts a new one; recovering closes it
        await MergeAsync(Row("a.txt", "PERMISSION_DENIED"));
        Assert.Equal(2, await CountAsync("SELECT COUNT(*) FROM Changes WHERE changeType = 'ERROR'"));
        await MergeAsync(Row("a.txt", HashA));
        Assert.Equal(0, await CountAsync("SELECT COUNT(*) FROM OpenErrors"));
    }

    [Fact]
    public async Task DeletedFileThatComesBackIsNew()
    {
        await MergeAsync(Row("a.txt", HashA));
        await MergeAsync(Row("b.txt", HashB));

        var back = await MergeAsync(Row("a.txt", HashA), Row("b.txt", HashB));

        Assert.Equal(1, back.Counts.New);
    }

    private static UploadRow Row(string relative, string hash, long? size = 1) => new($"{Root}/{relative}", size, hash, 1);

    private static ScanMetadata Meta(long started, IReadOnlyList<string> roots) =>
        new(1, started, started + 5, 3, new AgentInfo("1.0.0", "PC", "Windows", 5, roots));

    private Task<MergeResult> MergeAsync(params UploadRow[] rows) => MergeAsync(Meta(_clock += 100, [Root]), rows);

    private async Task<MergeResult> MergeAsync(ScanMetadata meta, params UploadRow[] rows)
    {
        await using var connection = await _databases.OpenForWriteAsync(_client);
        return await Merger.MergeAsync(connection, meta, rows);
    }

    private async Task<long> CountAsync(string sql, string? hash = null)
    {
        await using var connection = await _databases.OpenForWriteAsync(_client);
        return await connection.LongAsync(sql, ("$h", hash));
    }
}
