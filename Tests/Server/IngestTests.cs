using Microsoft.Data.Sqlite;

using Server.Ingest;

using Tests.Client;

namespace Tests.Server;

public class UploadValidatorTests
{
    [Fact]
    public async Task ReadsAValidSnapshot()
    {
        using var temp = new TempDir();
        var db = await SnapshotAsync(temp, (1, "c:/a.txt", new string('a', 64)), (null, "c:/locked.txt", "LOCKED"));

        var (rows, error) = await UploadValidator.ReadAsync(db);

        Assert.Equal("", error);
        Assert.Equal(2, rows!.Count);
    }

    [Fact]
    public async Task RealHashWinsOverErrorForTheSamePath()
    {
        using var temp = new TempDir();
        var db = await SnapshotAsync(temp, (null, "c:/a.txt", "LOCKED"), (1, "c:/a.txt", new string('a', 64)));

        var (rows, _) = await UploadValidator.ReadAsync(db);

        Assert.Equal(new string('a', 64), Assert.Single(rows!).Hash);
    }

    [Theory]
    [InlineData(1L, "c:/a.txt", "NOT-A-HASH", "Bad hash")]
    [InlineData(null, "c:/a.txt", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Missing fileSize")]
    [InlineData(-1L, "c:/a.txt", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Bad fileSize")]
    [InlineData(1L, " ", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Empty filePath")]
    public async Task RejectsBadRows(long? size, string path, string hash, string expected)
    {
        using var temp = new TempDir();
        var db = await SnapshotAsync(temp, (size, path, hash));

        var (rows, error) = await UploadValidator.ReadAsync(db);

        Assert.Null(rows);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RejectsAFileThatIsNotSqlite()
    {
        using var temp = new TempDir();
        var path = temp.File("junk.db", "this is not a database");

        var (rows, error) = await UploadValidator.ReadAsync(path);

        Assert.Null(rows);
        Assert.NotEmpty(error);
    }

    private static async Task<string> SnapshotAsync(TempDir temp, params (long? Size, string Path, string Hash)[] rows)
    {
        var path = Path.Combine(temp.Path, Guid.NewGuid().ToString("N") + ".db");
        await using (var connection = new SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            var create = connection.CreateCommand();
            create.CommandText = "CREATE TABLE Data (Key INTEGER PRIMARY KEY, fileSize INTEGER, filePath TEXT NOT NULL, hash TEXT NOT NULL, hashDate INTEGER NOT NULL)";
            await create.ExecuteNonQueryAsync();
            foreach (var (size, filePath, hash) in rows)
            {
                var insert = connection.CreateCommand();
                insert.CommandText = "INSERT INTO Data (fileSize, filePath, hash, hashDate) VALUES ($s, $p, $h, 1)";
                insert.Parameters.AddWithValue("$s", (object?)size ?? DBNull.Value);
                insert.Parameters.AddWithValue("$p", filePath);
                insert.Parameters.AddWithValue("$h", hash);
                await insert.ExecuteNonQueryAsync();
            }
        }

        return path;
    }
}

public class ScanMetadataTests
{
    private const string Valid = """
        { "schemaVersion": 1, "scanStartedAt": 100, "scanFinishedAt": 160, "foldersScanned": 3,
          "agent": { "clientVersion": "1.0.0", "hostname": "PC", "os": "Windows", "scanIntervalMinutes": 5, "directories": ["c:/test"] } }
        """;

    [Fact]
    public void ParsesValidMetadata()
    {
        var meta = ScanMetadata.Parse(Valid, out var error);

        Assert.Equal("", error);
        Assert.Equal(100, meta!.ScanStartedAt);
        Assert.Equal(["c:/test"], meta.Agent.Directories);
    }

    [Theory]
    [InlineData("\"schemaVersion\": 1", "\"schemaVersion\": 2", "schemaVersion")]
    [InlineData("\"scanFinishedAt\": 160", "\"scanFinishedAt\": 50", "scanFinishedAt")]
    [InlineData("\"foldersScanned\": 3", "\"foldersScanned\": -1", "foldersScanned")]
    [InlineData("\"directories\": [\"c:/test\"]", "\"directories\": []", "directories")]
    [InlineData("\"hostname\": \"PC\"", "\"hostname\": \"\"", "hostname")]
    public void RejectsInvalidMetadata(string find, string replace, string expected)
    {
        Assert.Null(ScanMetadata.Parse(Valid.Replace(find, replace, StringComparison.Ordinal), out var error));
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsNonJson()
    {
        Assert.Null(ScanMetadata.Parse("not json", out _));
        Assert.Null(ScanMetadata.Parse(null, out _));
    }
}
