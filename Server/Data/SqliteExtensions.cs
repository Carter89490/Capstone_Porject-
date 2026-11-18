using Microsoft.Data.Sqlite;

namespace Server.Data;

/// <summary>Small helpers so every query stays parameterized and short to write.</summary>
internal static class SqliteExtensions
{
    public static SqliteCommand Command(this SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    public static Task<int> ExecuteAsync(this SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters) =>
        connection.ExecuteAsync(null, sql, parameters);

    public static async Task<int> ExecuteAsync(this SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.Command(tx, sql, parameters);
        return await command.ExecuteNonQueryAsync();
    }

    public static Task<object?> ScalarAsync(this SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters) =>
        connection.ScalarAsync(null, sql, parameters);

    public static async Task<object?> ScalarAsync(this SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.Command(tx, sql, parameters);
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public static async Task<long> LongAsync(this SqliteConnection connection, SqliteTransaction? tx, string sql, params (string Name, object? Value)[] parameters) =>
        Convert.ToInt64(await connection.ScalarAsync(tx, sql, parameters) ?? 0L, System.Globalization.CultureInfo.InvariantCulture);

    public static Task<long> LongAsync(this SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters) =>
        connection.LongAsync(null, sql, parameters);

    public static Task<List<T>> QueryAsync<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters) =>
        connection.QueryAsync(null, sql, map, parameters);

    public static async Task<List<T>> QueryAsync<T>(this SqliteConnection connection, SqliteTransaction? tx, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
    {
        await using var command = connection.Command(tx, sql, parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync())
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    public static async Task<T?> QuerySingleAsync<T>(this SqliteConnection connection, string sql, Func<SqliteDataReader, T> map, params (string Name, object? Value)[] parameters)
        where T : class
    {
        var rows = await connection.QueryAsync(sql, map, parameters);
        return rows.Count > 0 ? rows[0] : null;
    }

    public static long? Int64OrNull(this SqliteDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? null : reader.GetInt64(i);
    }

    public static double? DoubleOrNull(this SqliteDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? null : reader.GetDouble(i);
    }

    public static string? StringOrNull(this SqliteDataReader reader, string column)
    {
        var i = reader.GetOrdinal(column);
        return reader.IsDBNull(i) ? null : reader.GetString(i);
    }

    public static long Int64(this SqliteDataReader reader, string column) => reader.GetInt64(reader.GetOrdinal(column));

    public static string String(this SqliteDataReader reader, string column) => reader.GetString(reader.GetOrdinal(column));

    /// <summary>Escapes %, _ and \ for a LIKE prefix match used with ESCAPE '\'.</summary>
    public static string LikePrefix(string prefix) =>
        prefix.Replace("\\", "\\\\", StringComparison.Ordinal)
              .Replace("%", "\\%", StringComparison.Ordinal)
              .Replace("_", "\\_", StringComparison.Ordinal) + "%";
}
