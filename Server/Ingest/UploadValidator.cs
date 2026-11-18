using Microsoft.Data.Sqlite;

using Server.Data;

namespace Server.Ingest;

internal sealed record UploadRow(string FilePath, long? FileSize, string Hash, long HashDate);

/// <summary>
/// Reads an uploaded snapshot, which is untrusted: read-only, no pooling, integrity checked, and
/// only the Data table is touched. See docs/server-spec.md, "Upload handling".
/// </summary>
internal static class UploadValidator
{
    private static readonly string[] SharedColumns = ["Key", "fileSize", "filePath", "hash", "hashDate"];

    public static async Task<(List<UploadRow>? Rows, string Error)> ReadAsync(string path)
    {
        var connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString();

        try
        {
            await using var connection = new SqliteConnection(connectionString);
            await connection.OpenAsync();

            if (await connection.ScalarAsync("PRAGMA quick_check") as string != "ok")
            {
                return (null, "Uploaded DB is corrupt");
            }

            var columns = await connection.QueryAsync("PRAGMA table_info(Data)", r => r.String("name"));
            if (SharedColumns.Any(c => !columns.Contains(c, StringComparer.Ordinal)))
            {
                return (null, "Uploaded DB does not match the shared schema");
            }

            var rows = new Dictionary<string, UploadRow>(StringComparer.Ordinal);
            await using var command = connection.Command(null, "SELECT fileSize, filePath, hash, hashDate FROM Data");
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                if (reader.IsDBNull(1) || reader.IsDBNull(2) || reader.IsDBNull(3)
                    || reader.GetFieldType(1) != typeof(string) || reader.GetFieldType(2) != typeof(string)
                    || reader.GetFieldType(3) != typeof(long))
                {
                    return (null, "A row has a missing or mistyped filePath, hash or hashDate");
                }

                var filePath = reader.GetString(1);
                var hash = reader.GetString(2);
                var hashDate = reader.GetInt64(3);
                var isError = HashCodes.IsError(hash);

                if (string.IsNullOrWhiteSpace(filePath))
                {
                    return (null, "Empty filePath");
                }

                if (!HashCodes.IsHash(hash) && !isError)
                {
                    return (null, "Bad hash for " + filePath);
                }

                // A whole number of KiB, >= 0. NULL is allowed only on error rows.
                long? fileSize = null;
                if (reader.IsDBNull(0))
                {
                    if (!isError)
                    {
                        return (null, "Missing fileSize for " + filePath);
                    }
                }
                else if (reader.GetFieldType(0) != typeof(long) || reader.GetInt64(0) < 0)
                {
                    return (null, "Bad fileSize for " + filePath);
                }
                else
                {
                    fileSize = reader.GetInt64(0);
                }

                // If a path repeats: a real hash beats an error code, then the later hashDate wins
                var row = new UploadRow(filePath, fileSize, hash, hashDate);
                if (!rows.TryGetValue(filePath, out var existing)
                    || (HashCodes.IsError(existing.Hash) && !isError)
                    || (HashCodes.IsError(existing.Hash) == isError && hashDate > existing.HashDate))
                {
                    rows[filePath] = row;
                }
            }

            return (rows.Values.ToList(), string.Empty);
        }
        catch (SqliteException)
        {
            return (null, "Uploaded file is not a readable SQLite database");
        }
    }
}
