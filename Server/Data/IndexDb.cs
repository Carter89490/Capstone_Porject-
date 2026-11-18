using Microsoft.Data.Sqlite;

using Server.Security;

namespace Server.Data;

internal sealed record ClientRow(
    string ClientId,
    string DisplayName,
    string? Notes,
    string Status,
    long CreatedAt,
    string CreatedBy,
    long? EnrolledAt,
    string DbFile,
    string? Hostname,
    string? Os,
    string? ClientVersion,
    double? ScanIntervalMinutes,
    string? DirectoriesJson,
    long? FirstUploadAt,
    long? LastUploadAt,
    long? LastScanStartedAt);

internal sealed record UserRow(
    string Username,
    string PasswordHash,
    string Role,
    bool Disabled,
    long CreatedAt,
    long? LastLoginAt,
    int FailedLogins,
    long? LockedUntil);

internal sealed record AlertRow(
    long AlertId,
    string ClientId,
    string DisplayName,
    string Type,
    string Message,
    long FirstAt,
    long LastAt,
    long Count,
    long? AcknowledgedAt,
    string? AcknowledgedBy);

internal sealed record EnrollResult(string ClientId, string ApiKey);

internal static class Clock
{
    public static long UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}

/// <summary>
/// index.db: clients, API keys, enrollment tokens, portal users, alerts and the audit log.
/// See docs/server-spec.md, "Storage". It changes only on uploads, enrollments, admin actions and logins.
/// </summary>
internal sealed class IndexDb(string path)
{
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS Clients (
            clientId            TEXT PRIMARY KEY,
            displayName         TEXT NOT NULL,
            notes               TEXT,
            status              TEXT NOT NULL CHECK (status IN ('pending', 'active', 'revoked')),
            createdAt           INTEGER NOT NULL,
            createdBy           TEXT NOT NULL,
            enrolledAt          INTEGER,
            dbFile              TEXT NOT NULL,
            hostname            TEXT,
            os                  TEXT,
            clientVersion       TEXT,
            scanIntervalMinutes REAL,
            directoriesJson     TEXT,
            firstUploadAt       INTEGER,
            lastUploadAt        INTEGER,
            lastScanStartedAt   INTEGER
        );
        CREATE TABLE IF NOT EXISTS ApiKeys (
            keyId     TEXT PRIMARY KEY,
            clientId  TEXT NOT NULL REFERENCES Clients(clientId),
            salt      BLOB NOT NULL,
            hash      BLOB NOT NULL,
            createdAt INTEGER NOT NULL,
            revokedAt INTEGER
        );
        CREATE UNIQUE INDEX IF NOT EXISTS IX_ApiKeys_OneLive ON ApiKeys(clientId) WHERE revokedAt IS NULL;
        CREATE TABLE IF NOT EXISTS EnrollmentTokens (
            tokenId   TEXT PRIMARY KEY,
            clientId  TEXT NOT NULL REFERENCES Clients(clientId),
            salt      BLOB NOT NULL,
            hash      BLOB NOT NULL,
            createdAt INTEGER NOT NULL,
            createdBy TEXT NOT NULL,
            expiresAt INTEGER NOT NULL,
            usedAt    INTEGER,
            revokedAt INTEGER
        );
        CREATE TABLE IF NOT EXISTS PortalUsers (
            username     TEXT PRIMARY KEY,
            passwordHash TEXT NOT NULL,
            role         TEXT NOT NULL CHECK (role IN ('admin', 'viewer')),
            disabled     INTEGER NOT NULL DEFAULT 0,
            createdAt    INTEGER NOT NULL,
            lastLoginAt  INTEGER,
            failedLogins INTEGER NOT NULL DEFAULT 0,
            lockedUntil  INTEGER
        );
        CREATE TABLE IF NOT EXISTS AuditLog (
            eventId  INTEGER PRIMARY KEY,
            at       INTEGER NOT NULL,
            username TEXT,
            action   TEXT NOT NULL,
            target   TEXT,
            detail   TEXT,
            remoteIp TEXT
        );
        CREATE TABLE IF NOT EXISTS Alerts (
            alertId        INTEGER PRIMARY KEY,
            clientId       TEXT NOT NULL REFERENCES Clients(clientId),
            type           TEXT NOT NULL,
            message        TEXT NOT NULL,
            firstAt        INTEGER NOT NULL,
            lastAt         INTEGER NOT NULL,
            count          INTEGER NOT NULL DEFAULT 1,
            acknowledgedAt INTEGER,
            acknowledgedBy TEXT
        );
        CREATE UNIQUE INDEX IF NOT EXISTS IX_Alerts_Open ON Alerts(clientId, type) WHERE acknowledgedAt IS NULL;
        """;

    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = path,
        Mode = SqliteOpenMode.ReadWriteCreate,
    }.ToString();

    public async Task<SqliteConnection> OpenAsync()
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync();
        return connection;
    }

    public async Task InitializeAsync()
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path));
        if (directory is not null)
        {
            Directory.CreateDirectory(directory);
        }

        await using var connection = await OpenAsync();
        await connection.ExecuteAsync("PRAGMA journal_mode = WAL;");
        await connection.ExecuteAsync(Schema);
    }

    // ---------------- Portal users ----------------

    /// <summary>Creates the first admin when no users exist. Returns false if users already exist.</summary>
    public async Task<bool> EnsureFirstAdminAsync(string passwordHash)
    {
        await using var connection = await OpenAsync();
        if (await connection.LongAsync("SELECT COUNT(*) FROM PortalUsers") > 0)
        {
            return false;
        }

        await connection.ExecuteAsync(
            "INSERT INTO PortalUsers (username, passwordHash, role, createdAt) VALUES ('admin', $hash, 'admin', $now)",
            ("$hash", passwordHash), ("$now", Clock.UnixNow()));
        return true;
    }

    public async Task<bool> AnyUsersAsync()
    {
        await using var connection = await OpenAsync();
        return await connection.LongAsync("SELECT COUNT(*) FROM PortalUsers") > 0;
    }

    public async Task<UserRow?> GetUserAsync(string username)
    {
        await using var connection = await OpenAsync();
        return await connection.QuerySingleAsync("SELECT * FROM PortalUsers WHERE username = $u", ReadUser, ("$u", username));
    }

    public async Task<List<UserRow>> ListUsersAsync()
    {
        await using var connection = await OpenAsync();
        return await connection.QueryAsync("SELECT * FROM PortalUsers ORDER BY username", ReadUser);
    }

    public async Task<bool> CreateUserAsync(string username, string passwordHash, string role)
    {
        await using var connection = await OpenAsync();
        return await connection.ExecuteAsync(
            "INSERT INTO PortalUsers (username, passwordHash, role, createdAt) VALUES ($u, $h, $r, $now) ON CONFLICT DO NOTHING",
            ("$u", username), ("$h", passwordHash), ("$r", role), ("$now", Clock.UnixNow())) == 1;
    }

    public async Task<bool> UpdateUserAsync(string username, string? role, string? passwordHash, bool? disabled)
    {
        await using var connection = await OpenAsync();
        return await connection.ExecuteAsync(
            """
            UPDATE PortalUsers SET role = COALESCE($r, role), passwordHash = COALESCE($h, passwordHash),
                   disabled = COALESCE($d, disabled),
                   failedLogins = CASE WHEN $h IS NULL THEN failedLogins ELSE 0 END,
                   lockedUntil  = CASE WHEN $h IS NULL THEN lockedUntil ELSE NULL END
            WHERE username = $u
            """,
            ("$u", username), ("$r", role), ("$h", passwordHash), ("$d", disabled is null ? null : disabled.Value ? 1 : 0)) == 1;
    }

    /// <summary>Counts a failed login; 5 in a row lock the account for 15 minutes.</summary>
    public async Task RecordFailedLoginAsync(string username)
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(
            """
            UPDATE PortalUsers SET failedLogins = failedLogins + 1,
                   lockedUntil = CASE WHEN failedLogins + 1 >= 5 THEN $until ELSE NULL END
            WHERE username = $u
            """,
            ("$u", username), ("$until", Clock.UnixNow() + (15 * 60)));
    }

    public async Task RecordLoginAsync(string username)
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE PortalUsers SET failedLogins = 0, lockedUntil = NULL, lastLoginAt = $now WHERE username = $u",
            ("$u", username), ("$now", Clock.UnixNow()));
    }

    public async Task AuditAsync(string? username, string action, string? target, string? detail, string? remoteIp)
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(
            "INSERT INTO AuditLog (at, username, action, target, detail, remoteIp) VALUES ($at, $u, $a, $t, $d, $ip)",
            ("$at", Clock.UnixNow()), ("$u", username), ("$a", action), ("$t", target), ("$d", detail), ("$ip", remoteIp));
    }

    // ---------------- Clients, keys and enrollment ----------------

    public async Task<ClientRow?> GetClientAsync(string clientId)
    {
        await using var connection = await OpenAsync();
        return await connection.QuerySingleAsync("SELECT * FROM Clients WHERE clientId = $id", ReadClient, ("$id", clientId));
    }

    public async Task<List<ClientRow>> ListClientsAsync()
    {
        await using var connection = await OpenAsync();
        return await connection.QueryAsync("SELECT * FROM Clients ORDER BY displayName COLLATE NOCASE, clientId", ReadClient);
    }

    /// <summary>Creates a pending client with a fresh enrollment token, in one transaction.</summary>
    public async Task<(string ClientId, string Token)> CreateClientAsync(string displayName, string? notes, string createdBy, double tokenHours)
    {
        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        var taken = (await connection.QueryAsync(tx, "SELECT clientId FROM Clients", r => r.GetString(0)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var clientId = ClientIds.FromDisplayName(displayName, taken);
        await connection.ExecuteAsync(tx,
            """
            INSERT INTO Clients (clientId, displayName, notes, status, createdAt, createdBy, dbFile)
            VALUES ($id, $name, $notes, 'pending', $now, $by, $file)
            """,
            ("$id", clientId), ("$name", displayName), ("$notes", notes), ("$now", Clock.UnixNow()), ("$by", createdBy), ("$file", clientId + ".db"));
        var token = await IssueTokenAsync(connection, tx, clientId, createdBy, tokenHours);
        await tx.CommitAsync();
        return (clientId, token);
    }

    /// <summary>A new enrollment token for an existing client; earlier unused tokens stop working.</summary>
    public async Task<string> NewEnrollmentAsync(string clientId, string createdBy, double tokenHours)
    {
        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        var token = await IssueTokenAsync(connection, tx, clientId, createdBy, tokenHours);
        await tx.CommitAsync();
        return token;
    }

    private static async Task<string> IssueTokenAsync(SqliteConnection connection, SqliteTransaction tx, string clientId, string createdBy, double hours)
    {
        var now = Clock.UnixNow();
        await connection.ExecuteAsync(tx,
            "UPDATE EnrollmentTokens SET revokedAt = $now WHERE clientId = $id AND usedAt IS NULL AND revokedAt IS NULL",
            ("$now", now), ("$id", clientId));
        var token = Credentials.Issue(Credentials.EnrollmentTokenPrefix);
        await connection.ExecuteAsync(tx,
            """
            INSERT INTO EnrollmentTokens (tokenId, clientId, salt, hash, createdAt, createdBy, expiresAt)
            VALUES ($t, $id, $salt, $hash, $now, $by, $exp)
            """,
            ("$t", token.Id), ("$id", clientId), ("$salt", token.Salt), ("$hash", token.Hash), ("$now", now), ("$by", createdBy),
            ("$exp", now + (long)(hours * 3600)));
        return token.Text;
    }

    /// <summary>
    /// Swaps a valid enrollment token for a new API key (one transaction). Returns null for any
    /// invalid token, without saying why.
    /// </summary>
    public async Task<EnrollResult?> EnrollAsync(string tokenText, string hostname, string os, string clientVersion)
    {
        if (!Credentials.TryParse(tokenText, Credentials.EnrollmentTokenPrefix, out var tokenId, out var secret))
        {
            return null;
        }

        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        var now = Clock.UnixNow();
        var token = (await connection.QueryAsync(tx,
            """
            SELECT t.clientId, t.salt, t.hash, t.expiresAt, t.usedAt, t.revokedAt, c.status
            FROM EnrollmentTokens t JOIN Clients c ON c.clientId = t.clientId WHERE t.tokenId = $t
            """,
            r => new
            {
                ClientId = r.String("clientId"),
                Salt = (byte[])r["salt"],
                Hash = (byte[])r["hash"],
                ExpiresAt = r.Int64("expiresAt"),
                Used = !r.IsDBNull(r.GetOrdinal("usedAt")) || !r.IsDBNull(r.GetOrdinal("revokedAt")),
                Status = r.String("status"),
            },
            ("$t", tokenId))).FirstOrDefault();

        if (token is null || token.Used || token.ExpiresAt < now || token.Status == "revoked"
            || !Credentials.Verify(secret, token.Salt, token.Hash))
        {
            return null;
        }

        await connection.ExecuteAsync(tx, "UPDATE EnrollmentTokens SET usedAt = $now WHERE tokenId = $t", ("$now", now), ("$t", tokenId));
        await connection.ExecuteAsync(tx, "UPDATE ApiKeys SET revokedAt = $now WHERE clientId = $id AND revokedAt IS NULL",
            ("$now", now), ("$id", token.ClientId));
        var key = Credentials.Issue(Credentials.ApiKeyPrefix);
        await connection.ExecuteAsync(tx,
            "INSERT INTO ApiKeys (keyId, clientId, salt, hash, createdAt) VALUES ($k, $id, $salt, $hash, $now)",
            ("$k", key.Id), ("$id", token.ClientId), ("$salt", key.Salt), ("$hash", key.Hash), ("$now", now));
        await connection.ExecuteAsync(tx,
            """
            UPDATE Clients SET status = 'active', enrolledAt = $now, hostname = $h, os = $os, clientVersion = $v
            WHERE clientId = $id
            """,
            ("$now", now), ("$h", hostname), ("$os", os), ("$v", clientVersion), ("$id", token.ClientId));
        await tx.CommitAsync();
        return new EnrollResult(token.ClientId, key.Text);
    }

    /// <summary>The client ID for a live API key on an active client, or null.</summary>
    public async Task<string?> AuthenticateApiKeyAsync(string keyText)
    {
        if (!Credentials.TryParse(keyText, Credentials.ApiKeyPrefix, out var keyId, out var secret))
        {
            return null;
        }

        await using var connection = await OpenAsync();
        var row = (await connection.QueryAsync(
            """
            SELECT k.clientId, k.salt, k.hash FROM ApiKeys k JOIN Clients c ON c.clientId = k.clientId
            WHERE k.keyId = $k AND k.revokedAt IS NULL AND c.status = 'active'
            """,
            r => (ClientId: r.String("clientId"), Salt: (byte[])r["salt"], Hash: (byte[])r["hash"]),
            ("$k", keyId))).FirstOrDefault();
        return row.ClientId is not null && Credentials.Verify(secret, row.Salt, row.Hash) ? row.ClientId : null;
    }

    public async Task RevokeClientAsync(string clientId)
    {
        await using var connection = await OpenAsync();
        await using var tx = (SqliteTransaction)await connection.BeginTransactionAsync();
        var now = Clock.UnixNow();
        await connection.ExecuteAsync(tx, "UPDATE ApiKeys SET revokedAt = $now WHERE clientId = $id AND revokedAt IS NULL", ("$now", now), ("$id", clientId));
        await connection.ExecuteAsync(tx,
            "UPDATE EnrollmentTokens SET revokedAt = $now WHERE clientId = $id AND usedAt IS NULL AND revokedAt IS NULL",
            ("$now", now), ("$id", clientId));
        await connection.ExecuteAsync(tx, "UPDATE Clients SET status = 'revoked' WHERE clientId = $id", ("$id", clientId));
        await tx.CommitAsync();
    }

    public async Task EditClientAsync(string clientId, string? displayName, string? notes)
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(
            "UPDATE Clients SET displayName = COALESCE($n, displayName), notes = COALESCE($notes, notes) WHERE clientId = $id",
            ("$n", displayName), ("$notes", notes), ("$id", clientId));
    }

    public async Task UpdateAfterUploadAsync(string clientId, Ingest.ScanMetadata meta)
    {
        await using var connection = await OpenAsync();
        var now = Clock.UnixNow();
        await connection.ExecuteAsync(
            """
            UPDATE Clients SET hostname = $h, os = $os, clientVersion = $v, scanIntervalMinutes = $i,
                   directoriesJson = $dirs, firstUploadAt = COALESCE(firstUploadAt, $now),
                   lastUploadAt = $now, lastScanStartedAt = $started
            WHERE clientId = $id
            """,
            ("$h", meta.Agent.Hostname), ("$os", meta.Agent.Os), ("$v", meta.Agent.ClientVersion),
            ("$i", meta.Agent.ScanIntervalMinutes), ("$dirs", System.Text.Json.JsonSerializer.Serialize(meta.Agent.Directories)),
            ("$now", now), ("$started", meta.ScanStartedAt), ("$id", clientId));
    }

    // ---------------- Alerts ----------------

    /// <summary>One open alert per client and type; a repeat bumps its count instead of adding rows.</summary>
    public async Task RaiseAlertAsync(string clientId, string type, string message)
    {
        await using var connection = await OpenAsync();
        await connection.ExecuteAsync(
            """
            INSERT INTO Alerts (clientId, type, message, firstAt, lastAt, count) VALUES ($id, $type, $msg, $now, $now, 1)
            ON CONFLICT (clientId, type) WHERE acknowledgedAt IS NULL
            DO UPDATE SET lastAt = $now, count = count + 1, message = $msg
            """,
            ("$id", clientId), ("$type", type), ("$msg", message), ("$now", Clock.UnixNow()));
    }

    public async Task<(List<AlertRow> Items, long Total)> ListAlertsAsync(bool includeAcknowledged, int page, int pageSize)
    {
        await using var connection = await OpenAsync();
        var all = includeAcknowledged ? 1 : 0;
        var total = await connection.LongAsync("SELECT COUNT(*) FROM Alerts WHERE $all = 1 OR acknowledgedAt IS NULL", ("$all", all));
        var items = await connection.QueryAsync(
            """
            SELECT a.*, c.displayName FROM Alerts a JOIN Clients c ON c.clientId = a.clientId
            WHERE $all = 1 OR a.acknowledgedAt IS NULL ORDER BY a.lastAt DESC LIMIT $size OFFSET $offset
            """,
            r => new AlertRow(r.Int64("alertId"), r.String("clientId"), r.String("displayName"), r.String("type"), r.String("message"),
                r.Int64("firstAt"), r.Int64("lastAt"), r.Int64("count"), r.Int64OrNull("acknowledgedAt"), r.StringOrNull("acknowledgedBy")),
            ("$all", all), ("$size", pageSize), ("$offset", (page - 1) * pageSize));
        return (items, total);
    }

    public async Task<long> CountOpenAlertsAsync()
    {
        await using var connection = await OpenAsync();
        return await connection.LongAsync("SELECT COUNT(*) FROM Alerts WHERE acknowledgedAt IS NULL");
    }

    public async Task<bool> AcknowledgeAlertAsync(long alertId, string username)
    {
        await using var connection = await OpenAsync();
        return await connection.ExecuteAsync(
            "UPDATE Alerts SET acknowledgedAt = $now, acknowledgedBy = $u WHERE alertId = $id AND acknowledgedAt IS NULL",
            ("$now", Clock.UnixNow()), ("$u", username), ("$id", alertId)) == 1;
    }

    private static ClientRow ReadClient(SqliteDataReader r) => new(
        r.String("clientId"), r.String("displayName"), r.StringOrNull("notes"), r.String("status"),
        r.Int64("createdAt"), r.String("createdBy"), r.Int64OrNull("enrolledAt"), r.String("dbFile"),
        r.StringOrNull("hostname"), r.StringOrNull("os"), r.StringOrNull("clientVersion"), r.DoubleOrNull("scanIntervalMinutes"),
        r.StringOrNull("directoriesJson"), r.Int64OrNull("firstUploadAt"), r.Int64OrNull("lastUploadAt"), r.Int64OrNull("lastScanStartedAt"));

    private static UserRow ReadUser(SqliteDataReader r) => new(
        r.String("username"), r.String("passwordHash"), r.String("role"), r.Int64("disabled") != 0,
        r.Int64("createdAt"), r.Int64OrNull("lastLoginAt"), (int)r.Int64("failedLogins"), r.Int64OrNull("lockedUntil"));
}
