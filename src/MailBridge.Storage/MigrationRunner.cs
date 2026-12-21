using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace MailBridge.Storage;

/// <summary>Applies the embedded schema migrations to a metadata database and records their checksums.</summary>
public sealed class MigrationRunner
{
    private const string TimestampFormat = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";
    private const string CreateSchemaVersionTableSql = """
        CREATE TABLE IF NOT EXISTS schema_version (
            version TEXT NOT NULL PRIMARY KEY,
            checksum TEXT NOT NULL,
            applied_utc TEXT NOT NULL
        );
        """;

    private static readonly Lazy<IReadOnlyList<EmbeddedMigration>> _migrations = new(LoadMigrations, LazyThreadSafetyMode.PublicationOnly);

    /// <summary>Initializes a new instance of the runner over the migrations embedded in this assembly.</summary>
    public MigrationRunner()
    {
    }

    /// <summary>
    /// Applies every embedded migration that is not yet recorded in <c>schema_version</c>, in version order.
    /// A recorded migration whose checksum differs from the embedded script is an error.
    /// </summary>
    /// <param name="connection">An open connection to the metadata database.</param>
    /// <param name="cancellationToken">Cancels the operation.</param>
    /// <returns>The versions of the migrations that this call applied.</returns>
    public async Task<IReadOnlyList<string>> ApplyAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(connection);
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await using (SqliteCommand ensure = connection.CreateCommand())
            {
                ensure.CommandText = CreateSchemaVersionTableSql;
                await ensure.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            Dictionary<string, string> applied = new(StringComparer.Ordinal);
            await using (SqliteCommand select = connection.CreateCommand())
            {
                select.CommandText = "SELECT version, checksum FROM schema_version;";
                await using SqliteDataReader reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    applied[reader.GetString(0)] = reader.GetString(1);
                }
            }

            IReadOnlyList<EmbeddedMigration> migrations = _migrations.Value;
            if (migrations.Count == 0)
            {
                throw new MailStoreException("MigrationRunner.ApplyAsync: no embedded migrations were found in the storage assembly.");
            }

            List<string> newlyApplied = [];
            foreach (EmbeddedMigration migration in migrations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (applied.TryGetValue(migration.Version, out string? recordedChecksum))
                {
                    if (!string.Equals(recordedChecksum, migration.Checksum, StringComparison.Ordinal))
                    {
                        throw new MailStoreException(
                            "MigrationRunner.ApplyAsync: checksum mismatch for applied migration '" + migration.Version
                            + "'. Recorded '" + recordedChecksum + "', embedded '" + migration.Checksum + "'.");
                    }

                    continue;
                }

                await ApplyMigrationAsync(connection, migration, cancellationToken).ConfigureAwait(false);
                newlyApplied.Add(migration.Version);
            }

            return newlyApplied;
        }
        catch (SqliteException ex)
        {
            throw new MailStoreException("MigrationRunner.ApplyAsync failed: " + ex.Message, ex);
        }
    }

    /// <summary>Lists the versions and checksums of the migrations embedded in this assembly, in version order.</summary>
    /// <returns>The embedded migration versions paired with their lowercase SHA-256 checksums.</returns>
    internal static IReadOnlyList<(string Version, string Checksum)> GetEmbeddedMigrationInfo()
    {
        return _migrations.Value.Select(static migration => (migration.Version, migration.Checksum)).ToList();
    }

    private static async Task ApplyMigrationAsync(SqliteConnection connection, EmbeddedMigration migration, CancellationToken cancellationToken)
    {
        using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        await using (SqliteCommand apply = connection.CreateCommand())
        {
            apply.Transaction = transaction;
            apply.CommandText = migration.Sql;
            await apply.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (SqliteCommand record = connection.CreateCommand())
        {
            record.Transaction = transaction;
            record.CommandText = "INSERT INTO schema_version (version, checksum, applied_utc) VALUES (@version, @checksum, @applied_utc);";
            record.Parameters.AddWithValue("@version", migration.Version);
            record.Parameters.AddWithValue("@checksum", migration.Checksum);
            record.Parameters.AddWithValue(
                "@applied_utc",
                DateTimeOffset.UtcNow.ToString(TimestampFormat, CultureInfo.InvariantCulture));
            await record.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IReadOnlyList<EmbeddedMigration> LoadMigrations()
    {
        const string marker = ".Migrations.";
        const string extension = ".sql";
        Assembly assembly = typeof(MigrationRunner).Assembly;
        List<EmbeddedMigration> migrations = [];
        foreach (string resourceName in assembly.GetManifestResourceNames())
        {
            if (!resourceName.EndsWith(extension, StringComparison.Ordinal))
            {
                continue;
            }

            int markerIndex = resourceName.LastIndexOf(marker, StringComparison.Ordinal);
            if (markerIndex < 0)
            {
                continue;
            }

            string fileName = resourceName[(markerIndex + marker.Length)..];
            if (fileName.Length <= extension.Length)
            {
                continue;
            }

            string version = fileName[..^extension.Length];
            using Stream? stream = assembly.GetManifestResourceStream(resourceName);
            if (stream is null)
            {
                continue;
            }

            using MemoryStream buffer = new();
            stream.CopyTo(buffer);
            byte[] bytes = buffer.ToArray();
            string sql = Encoding.UTF8.GetString(bytes);
            string checksum = Convert.ToHexStringLower(SHA256.HashData(bytes));
            migrations.Add(new EmbeddedMigration(version, sql, checksum));
        }

        migrations.Sort(static (left, right) => string.CompareOrdinal(left.Version, right.Version));
        return migrations;
    }

    private sealed record EmbeddedMigration(string Version, string Sql, string Checksum);
}
