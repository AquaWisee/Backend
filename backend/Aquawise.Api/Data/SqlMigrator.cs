using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Aquawise.Api.Data;

/// <summary>
/// Applies the embedded Data/Migrations/NNNN_name.sql files in name order.
/// Each file runs in its own transaction and is recorded in schema_migrations with
/// a SHA-256 checksum. An advisory lock stops two API instances migrating at once.
/// Editing a file that was already applied stops startup: add a new file instead.
/// </summary>
public sealed class SqlMigrator(string connectionString, ILogger<SqlMigrator> logger)
{
    private const long LockKey = 0x41515541_57495345; // "AQUAWISE"
    private const string ResourcePrefix = "migrations/";

    public static IReadOnlyList<(string Version, string Name, string Sql)> LoadEmbedded()
    {
        var asm = typeof(SqlMigrator).Assembly;
        return asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal)
            .Select(n =>
            {
                var file = n[ResourcePrefix.Length..^4];               // 0001_initial_schema
                var version = file.Split('_', 2)[0];                     // 0001
                using var stream = asm.GetManifestResourceStream(n)!;
                using var reader = new StreamReader(stream, Encoding.UTF8);
                return (version, file, reader.ReadToEnd());
            })
            .ToList();
    }

    public async Task MigrateAsync(CancellationToken ct = default)
    {
        await using var conn = new NpgsqlConnection(connectionString);
        await conn.OpenAsync(ct);

        await using (var cmd = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", conn))
        {
            cmd.Parameters.AddWithValue("k", LockKey);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        try
        {
            await Exec(conn, null, """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                  version     varchar(10)  PRIMARY KEY,
                  name        varchar(120) NOT NULL,
                  checksum    char(64)     NOT NULL,
                  applied_at  timestamptz  NOT NULL DEFAULT now()
                )
                """, ct);

            var applied = new Dictionary<string, string>();
            await using (var cmd = new NpgsqlCommand("SELECT version, checksum FROM schema_migrations", conn))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) applied[r.GetString(0)] = r.GetString(1);

            var pending = 0;
            foreach (var (version, name, sql) in LoadEmbedded())
            {
                var checksum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sql)));
                if (applied.TryGetValue(version, out var existing))
                {
                    if (existing != checksum)
                        throw new InvalidOperationException(
                            $"Migration {name} was changed after it was applied (checksum mismatch). " +
                            "Never edit an applied migration; add a new one.");
                    continue;
                }

                logger.LogInformation("Applying migration {Migration}", name);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await Exec(conn, tx, sql, ct);
                await using (var cmd = new NpgsqlCommand(
                    "INSERT INTO schema_migrations (version, name, checksum) VALUES (@v, @n, @c)", conn, tx))
                {
                    cmd.Parameters.AddWithValue("v", version);
                    cmd.Parameters.AddWithValue("n", name);
                    cmd.Parameters.AddWithValue("c", checksum);
                    await cmd.ExecuteNonQueryAsync(ct);
                }
                await tx.CommitAsync(ct);
                pending++;
            }

            logger.LogInformation("Database schema is current ({Applied} migration(s) applied now)", pending);
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", conn);
            unlock.Parameters.AddWithValue("k", LockKey);
            await unlock.ExecuteNonQueryAsync(CancellationToken.None);
        }

        // New enum types may have been created; make pooled connections reload them.
        NpgsqlConnection.ClearAllPools();
    }

    private static async Task Exec(NpgsqlConnection conn, NpgsqlTransaction? tx, string sql, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = 300 };
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
