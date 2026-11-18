using System.Collections.Concurrent;

using Microsoft.Data.Sqlite;

namespace Server.Data;

/// <summary>
/// One SQLite DB per client (<c>&lt;dataDir&gt;/&lt;clientId&gt;.db</c>), created on its first upload.
/// See docs/server-spec.md, "Per-client DB".
/// </summary>
internal sealed class ClientDatabases(string dataDir)
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS Data (
            Key      INTEGER PRIMARY KEY,
            fileSize INTEGER,
            filePath TEXT    NOT NULL,
            hash     TEXT    NOT NULL,
            hashDate INTEGER NOT NULL,
            active   INTEGER NOT NULL DEFAULT 1 CHECK (active IN (0, 1))
        );
        CREATE UNIQUE INDEX IF NOT EXISTS IX_Data_ActivePath ON Data(filePath) WHERE active = 1;
        CREATE INDEX IF NOT EXISTS IX_Data_Path ON Data(filePath);
        CREATE TABLE IF NOT EXISTS Scans (
            scanId           INTEGER PRIMARY KEY,
            scanStartedAt    INTEGER NOT NULL UNIQUE,
            scanFinishedAt   INTEGER NOT NULL,
            receivedAt       INTEGER NOT NULL,
            foldersScanned   INTEGER NOT NULL,
            filesFound       INTEGER NOT NULL,
            hashedCount      INTEGER NOT NULL,
            errorCount       INTEGER NOT NULL,
            newCount         INTEGER NOT NULL,
            changedCount     INTEGER NOT NULL,
            deletedCount     INTEGER NOT NULL,
            unmonitoredCount INTEGER NOT NULL,
            unchangedCount   INTEGER NOT NULL
        );
        CREATE TABLE IF NOT EXISTS Changes (
            changeId       INTEGER PRIMARY KEY,
            scanId         INTEGER NOT NULL REFERENCES Scans(scanId),
            changeType     TEXT    NOT NULL CHECK (changeType IN ('NEW', 'CHANGED', 'DELETED', 'UNMONITORED', 'ERROR')),
            filePath       TEXT    NOT NULL,
            oldKey         INTEGER,
            newKey         INTEGER,
            oldHash        TEXT,
            newHash        TEXT,
            lastSeenScanId INTEGER REFERENCES Scans(scanId),
            seenCount      INTEGER
        );
        CREATE INDEX IF NOT EXISTS IX_Changes_Scan ON Changes(scanId);
        CREATE INDEX IF NOT EXISTS IX_Changes_Path ON Changes(filePath);
        CREATE TABLE IF NOT EXISTS OpenErrors (
            filePath TEXT PRIMARY KEY,
            changeId INTEGER NOT NULL REFERENCES Changes(changeId)
        );
        """;

    private readonly ConcurrentDictionary<string, bool> _initialized = new(StringComparer.Ordinal);

    public string PathFor(ClientRow client) => Path.Combine(dataDir, client.DbFile);

    /// <summary>For uploads: creates the DB and its tables the first time.</summary>
    public async Task<SqliteConnection> OpenForWriteAsync(ClientRow client)
    {
        var path = PathFor(client);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
        }.ToString());
        await connection.OpenAsync();
        if (_initialized.TryAdd(path, true))
        {
            await connection.ExecuteAsync("PRAGMA journal_mode = WAL;");
            await connection.ExecuteAsync(Schema);
        }

        return connection;
    }

    /// <summary>For portal reads: read-only, or null if the client has never uploaded.</summary>
    public async Task<SqliteConnection?> OpenReadOnlyAsync(ClientRow client)
    {
        var path = PathFor(client);
        if (!File.Exists(path))
        {
            return null;
        }

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString());
        await connection.OpenAsync();
        return connection;
    }
}
