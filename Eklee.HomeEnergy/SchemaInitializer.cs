namespace Eklee.HomeEnergy;

using System.Globalization;
using Microsoft.Data.Sqlite;

internal static class SchemaInitializer
{
    internal static async Task InitializeAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        var root = Path.Combine(AppContext.BaseDirectory, "database");
        var versions = Directory.GetDirectories(root).Select(Path.GetFileName)
            .OfType<string>().Order(StringComparer.Ordinal).ToArray();
        if (versions.Length == 0 || versions.Any(version =>
            !DateTime.TryParseExact(version, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
            || !File.Exists(Path.Combine(root, version, "push.sql"))
            || !File.Exists(Path.Combine(root, version, "rollback.sql"))))
        {
            throw new InvalidOperationException("Invalid database migrations directory.");
        }

        await using var transaction = connection.BeginTransaction(deferred: false);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var schemaVersion = await command.ExecuteScalarAsync(cancellationToken);
        if (schemaVersion is not 0L)
        {
            throw new InvalidOperationException(
                $"Unsupported pre-release Home Energy schema version: {schemaVersion}. Start with a fresh data directory.");
        }

        command.CommandText = "CREATE TABLE IF NOT EXISTS SchemaMigrations (Version TEXT NOT NULL PRIMARY KEY);";
        await command.ExecuteNonQueryAsync(cancellationToken);
        command.CommandText = "SELECT Version FROM SchemaMigrations ORDER BY Version;";
        var applied = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                applied.Add(reader.GetString(0));
            }
        }

        if (!applied.SequenceEqual(versions.Take(applied.Count), StringComparer.Ordinal))
        {
            throw new InvalidOperationException("Database migration history does not match available migrations.");
        }

        foreach (var migration in versions.Skip(applied.Count))
        {
            command.CommandText = await File.ReadAllTextAsync(Path.Combine(root, migration, "push.sql"), cancellationToken);
            await command.ExecuteNonQueryAsync(cancellationToken);
            command.CommandText = "INSERT INTO SchemaMigrations (Version) VALUES ($version);";
            command.Parameters.AddWithValue("$version", migration);
            await command.ExecuteNonQueryAsync(cancellationToken);
            command.Parameters.Clear();
        }

        await transaction.CommitAsync(cancellationToken);
    }
}
