namespace Eklee.HomeEnergy;

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

internal interface IHomeEnergyStore
{
    Task InitializeAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<IntegrationKeyResponse>> ListKeysAsync(CancellationToken cancellationToken);
    Task<IntegrationKeyResponse?> GetKeyAsync(Guid id, CancellationToken cancellationToken);
    Task<CreatedIntegrationKeyResponse> CreateKeyAsync(string name, CancellationToken cancellationToken);
    Task<bool> RevokeKeyAsync(Guid id, CancellationToken cancellationToken);
    Task<bool> IsActiveKeyAsync(string key, CancellationToken cancellationToken);
}

internal sealed class HomeEnergyStore(string databasePath) : IHomeEnergyStore
{
    internal const int KeyLength = 64;

    private readonly string _connectionString = new SqliteConnectionStringBuilder { DataSource = databasePath }.ToString();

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
                    CREATE TABLE integration_keys (
                        id TEXT NOT NULL PRIMARY KEY,
                        name TEXT NOT NULL,
                        prefix TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        revoked INTEGER NOT NULL DEFAULT 0 CHECK (revoked IN (0, 1)),
                        digest BLOB NOT NULL UNIQUE
                    );
                    PRAGMA user_version = 2;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                break;
            case 1:
                command.CommandText = """
                    PRAGMA secure_delete = ON;
                    DROP TABLE settings;
                    PRAGMA user_version = 2;
                    """;
                await command.ExecuteNonQueryAsync(cancellationToken);
                break;
            case 2:
                break;
            default:
                throw new InvalidOperationException($"Unsupported Home Energy schema version: {version}.");
        }

        await transaction.CommitAsync(cancellationToken);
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

    private static IntegrationKeyResponse ReadKey(SqliteDataReader reader) =>
        new(Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
            DateTimeOffset.ParseExact(reader.GetString(3), "O", CultureInfo.InvariantCulture), reader.GetBoolean(4));

    private static byte[] Digest(string key) => SHA256.HashData(Encoding.ASCII.GetBytes(key));
}
