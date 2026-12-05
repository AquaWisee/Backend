using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace Aquawise.Api.Data;

/// <summary>
/// Raw SQL on the DbContext's own connection and transaction, for the statements EF
/// can't express: upserts with ON CONFLICT … DO UPDATE … RETURNING, and bucketed series.
/// Parameters are named (@name). Pass enum values as <see cref="PgLabel"/> strings and
/// cast in SQL (@type::alert_type); cast nullable ids too (@zone::uuid) so a null is typed.
/// </summary>
public static class Sql
{
    public static async Task<List<T>> QueryAsync<T>(this AquawiseDbContext db, string sql,
        Func<DbDataReader, T> map, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = Command(db, sql, args);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<T>();
            while (await reader.ReadAsync(ct)) rows.Add(map(reader));
            return rows;
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    public static async Task<T?> QuerySingleAsync<T>(this AquawiseDbContext db, string sql,
        Func<DbDataReader, T> map, CancellationToken ct, params (string Name, object? Value)[] args)
    {
        var rows = await db.QueryAsync(sql, map, ct, args);
        return rows.Count == 0 ? default : rows[0];
    }

    public static async Task<int> ExecuteAsync(this AquawiseDbContext db, string sql, CancellationToken ct,
        params (string Name, object? Value)[] args)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var cmd = Command(db, sql, args);
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private static NpgsqlCommand Command(AquawiseDbContext db, string sql, (string Name, object? Value)[] args)
    {
        var cmd = (NpgsqlCommand)db.Database.GetDbConnection().CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = (NpgsqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction();
        foreach (var (name, value) in args)
            cmd.Parameters.Add(new NpgsqlParameter(name, Normalize(value)));
        return cmd;
    }

    // timestamptz parameters must be UTC; a null becomes DBNull (typed by the SQL cast).
    private static object Normalize(object? value) => value switch
    {
        null => DBNull.Value,
        DateTimeOffset dto => dto.ToUniversalTime(),
        _ => value,
    };

    public static T? Nullable<T>(this DbDataReader r, int i) where T : struct =>
        r.IsDBNull(i) ? null : r.GetFieldValue<T>(i);
}
