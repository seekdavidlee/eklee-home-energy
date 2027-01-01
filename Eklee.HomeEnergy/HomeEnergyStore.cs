namespace Eklee.HomeEnergy;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

internal interface IHomeEnergyStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<SettingsResponse> GetSettingsAsync(CancellationToken cancellationToken);
    Task<SettingsResponse> UpdateSettingsAsync(string timeZone, string? providerSecret, CancellationToken cancellationToken);
    Task<IReadOnlyList<IntegrationKeyResponse>> ListKeysAsync(CancellationToken cancellationToken);
    Task<IntegrationKeyResponse?> GetKeyAsync(Guid id, CancellationToken cancellationToken);
    Task<CreatedIntegrationKeyResponse> CreateKeyAsync(string name, CancellationToken cancellationToken);
    Task<bool> RevokeKeyAsync(Guid id, CancellationToken cancellationToken);
    Task<bool> IsActiveKeyAsync(string key, CancellationToken cancellationToken);
}

internal sealed class HomeEnergyStore(string databasePath, IDataProtectionProvider protection) : IHomeEnergyStore
{
    internal const int KeyLength = 64;

    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();
    private readonly IDataProtector _protector = protection.CreateProtector("HomeEnergy.Settings.ProviderSecret.v1");

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        var version = (long)(await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("SQLite did not return a schema version."));
        switch (version)
        {
            case 0:
                command.CommandText = """
                    CREATE TABLE settings (
                        id INTEGER PRIMARY KEY CHECK (id = 1),
                        time_zone TEXT NOT NULL,
                        protected_provider_secret TEXT
                    );
                    INSERT INTO settings (id, time_zone) VALUES (1, 'UTC');
                    CREATE TABLE integration_keys (
                        id TEXT NOT NULL PRIMARY KEY,
                        name TEXT NOT NULL,
                        prefix TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        revoked INTEGER NOT NULL DEFAULT 0 CHECK (revoked IN (0, 1)),
                        digest BLOB NOT NULL UNIQUE
                    );
                    PRAGMA user_version = 1;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                break;
            case 1:
                break;
            default:
                throw new InvalidOperationException($"Unsupported Home Energy schema version: {version}.");
        }

        command.CommandText = "SELECT protected_provider_secret FROM settings WHERE id = 1;";
        if (await command.ExecuteScalarAsync(cancellationToken) is string protectedSecret)
        {
            // Fail at startup if a restored database is missing its original protection keys.
            _protector.Unprotect(protectedSecret);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<SettingsResponse> GetSettingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT time_zone, protected_provider_secret IS NOT NULL FROM settings WHERE id = 1;";
        return await ReadSettingsAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<SettingsResponse> UpdateSettingsAsync(string timeZone, string? providerSecret, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE settings SET time_zone = $timeZone,
                protected_provider_secret = CASE WHEN $replaceSecret THEN $secret ELSE protected_provider_secret END
            WHERE id = 1
            RETURNING time_zone, protected_provider_secret IS NOT NULL;
            """;
        command.Parameters.AddWithValue("$timeZone", timeZone);
        command.Parameters.AddWithValue("$replaceSecret", providerSecret is not null);
        command.Parameters.AddWithValue("$secret", string.IsNullOrEmpty(providerSecret) ? DBNull.Value : _protector.Protect(providerSecret));
        return await ReadSettingsAsync(command, cancellationToken);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<IntegrationKeyResponse>> ListKeysAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, prefix, created_at, revoked FROM integration_keys ORDER BY created_at DESC, id;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var keys = new List<IntegrationKeyResponse>();
        while (await reader.ReadAsync(cancellationToken))
        {
            keys.Add(ReadKey(reader));
        }

        return keys;
    }

    /// <inheritdoc/>
    public async Task<IntegrationKeyResponse?> GetKeyAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT id, name, prefix, created_at, revoked FROM integration_keys WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) ? ReadKey(reader) : null;
    }

    /// <inheritdoc/>
    public async Task<CreatedIntegrationKeyResponse> CreateKeyAsync(string name, CancellationToken cancellationToken)
    {
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(KeyLength / 2));
        var metadata = new IntegrationKeyResponse(Guid.NewGuid(), name, key[..3], DateTimeOffset.UtcNow, false);
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO integration_keys (id, name, prefix, created_at, digest)
            VALUES ($id, $name, $prefix, $createdAt, $digest);
            """;
        command.Parameters.AddWithValue("$id", metadata.Id.ToString("D"));
        command.Parameters.AddWithValue("$name", metadata.Name);
        command.Parameters.AddWithValue("$prefix", metadata.Prefix);
        command.Parameters.AddWithValue("$createdAt", metadata.CreatedAt.ToString("O", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$digest", Digest(key));
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new CreatedIntegrationKeyResponse(metadata, key);
    }

    /// <inheritdoc/>
    public async Task<bool> RevokeKeyAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "UPDATE integration_keys SET revoked = 1 WHERE id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        return await command.ExecuteNonQueryAsync(cancellationToken) != 0;
    }

    /// <inheritdoc/>
    public async Task<bool> IsActiveKeyAsync(string key, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM integration_keys WHERE digest = $digest AND revoked = 0;";
        command.Parameters.AddWithValue("$digest", Digest(key));
        return await command.ExecuteScalarAsync(cancellationToken) is not null;
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<SettingsResponse> ReadSettingsAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException("The Home Energy settings row is missing.");
        }

        return new SettingsResponse(reader.GetString(0), reader.GetBoolean(1));
    }

    private static IntegrationKeyResponse ReadKey(SqliteDataReader reader) =>
        new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
            DateTimeOffset.ParseExact(reader.GetString(3), "O", CultureInfo.InvariantCulture), reader.GetBoolean(4));

    private static byte[] Digest(string key) => SHA256.HashData(Encoding.ASCII.GetBytes(key));
}
