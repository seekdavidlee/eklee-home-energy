namespace Eklee.HomeEnergy.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

/// <summary>Exercises the real endpoint, transport, authorization, and persistence configuration.</summary>
public sealed partial class IntegrationEndpointsTests : IDisposable
{
    private const string KeysPath = "/api/admin/integration-keys";
    private const string SettingsPath = "/api/admin/settings";
    private const string StatusPath = "/api/integration/status";
    private const string DashboardPath = "/api/dashboard";
    private const string FeedThermostatsPath = "/api/thermostats";
    private const string FeedRuntimePath = "/api/hvac/runtime";
    private const string Tenant = "11111111-1111-1111-1111-111111111111";
    private const string Spa = "22222222-2222-2222-2222-222222222222";
    private const string Audience = "33333333-3333-3333-3333-333333333333";
    private const string AdminObjectId = "55555555-5555-5555-5555-555555555555";
    private const string Issuer = $"https://login.microsoftonline.com/{Tenant}/v2.0";

    private readonly X509Certificate2 _certificate;
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("home-energy-tests-");

    /// <summary>Creates isolated storage and a certificate trusted only by the test client.</summary>
    public IntegrationEndpointsTests()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        _certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }

    /// <summary>Verifies that each feed route requires the read-only integration header over HTTPS.</summary>
    [Theory]
    [InlineData(DashboardPath)]
    [InlineData(FeedThermostatsPath)]
    [InlineData(FeedRuntimePath)]
    public async Task GivenIntegrationFeed_WhenRequested_OnlyAnActiveIntegrationKeyOverHttpsIsAccepted(string path)
    {
        await using var app = Start(Path.Combine(_root.FullName, "feed-auth"));
        using var admin = CreateClient(app, isAdmin: true);
        using var created = await admin.PostAsJsonAsync(KeysPath, new { name = "HomeApp feed" });
        var issued = await ReadJsonAsync(created);
        var key = issued.GetProperty("key").GetString()!;
        using var client = CreateClient(app);
        using var missing = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal("IntegrationKey", Assert.Single(missing.Headers.WwwAuthenticate).Scheme);
        Assert.Equal(HttpStatusCode.Unauthorized,
            await SendKeyAsync(client, new string('0', 64), path, scheme: "IntegrationKey"));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendKeyAsync(client, key, path));
        using var jwt = await admin.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, jwt.StatusCode);
        using var plainHttp = CreateClient(app, https: false);
        Assert.Equal(HttpStatusCode.Unauthorized,
            await SendKeyAsync(plainHttp, key, path, pretendHttps: true, scheme: "IntegrationKey"));

        client.DefaultRequestHeaders.Authorization = new("IntegrationKey", key);
        using var accepted = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.True(accepted.Headers.CacheControl?.NoStore);
        using var write = await client.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, write.StatusCode);
        using var adminRoute = await client.GetAsync("/api/admin/thermostats");
        Assert.Equal(HttpStatusCode.Unauthorized, adminRoute.StatusCode);
        using var legacy = await client.GetAsync(StatusPath);
        Assert.Equal(HttpStatusCode.Unauthorized, legacy.StatusCode);
        using var revoke = await admin.DeleteAsync(created.Headers.Location);
        Assert.Equal(HttpStatusCode.NoContent, revoke.StatusCode);
        using var revoked = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _certificate.Dispose();
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    /// <summary>Checks one-time disclosure, transport restrictions, and revocation.</summary>
    [Fact]
    public async Task GivenAdmin_WhenKeyIsIssuedAndRevoked_OnlyItsHttpsReadRouteAcceptsIt()
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var admin = CreateClient(app, isAdmin: true);
        using var anonymous = CreateClient(app);
        using var plainHttp = CreateClient(app, https: false);

        using var createResponse = await admin.PostAsJsonAsync(KeysPath, new { name = "Home dashboard" });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        Assert.True(createResponse.Headers.CacheControl?.NoStore);
        var issued = await ReadJsonAsync(createResponse);
        var key = issued.GetProperty("key").GetString();
        Assert.Matches("^[A-F0-9]{64}$", key!);
        var location = createResponse.Headers.Location;
        using var listResponse = await admin.GetAsync(KeysPath);
        var listed = Assert.Single((await ReadJsonAsync(listResponse)).EnumerateArray());
        var metadata = issued.GetProperty("metadata");
        Assert.Equal(key![..3], listed.GetProperty("prefix").GetString());
        Assert.Equal(metadata.GetProperty("id").GetGuid(), listed.GetProperty("id").GetGuid());
        Assert.Equal("Home dashboard", listed.GetProperty("name").GetString());
        Assert.False(listed.GetProperty("revoked").GetBoolean());
        Assert.Equal(5, listed.EnumerateObject().Count());
        using var readResponse = await admin.GetAsync(location);
        Assert.False((await ReadJsonAsync(readResponse)).TryGetProperty("key", out _));

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(StatusPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendKeyAsync(anonymous, new string('0', 64), StatusPath));
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync(StatusPath)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await SendKeyAsync(anonymous, key, StatusPath));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendKeyAsync(anonymous, key, KeysPath));
        Assert.Equal(HttpStatusCode.Unauthorized, await SendKeyAsync(plainHttp, key, StatusPath, pretendHttps: true));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync(location)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, await SendKeyAsync(anonymous, key, StatusPath));
        using var revokedResponse = await admin.GetAsync(location);
        Assert.True((await ReadJsonAsync(revokedResponse)).GetProperty("revoked").GetBoolean());

        await using var connection = new SqliteConnection($"Data Source={Path.Combine(_root.FullName, "data", "home-energy.db")}");
        await connection.OpenAsync();
        await using var sql = connection.CreateCommand();
        sql.CommandText = "SELECT digest FROM integration_keys;";
        Assert.Equal(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(key)), Assert.IsType<byte[]>(await sql.ExecuteScalarAsync()));
    }

    /// <summary>Checks delegated authorization independently of client navigation.</summary>
    [Fact]
    public async Task GivenNonAdminOrMissingAccessToken_WhenManagingKeys_RequestsAreDenied()
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var user = CreateClient(app, isAdmin: false);
        using var admin = CreateClient(app, isAdmin: true);
        using var signedOut = CreateClient(app);
        using var publicClient = CreateClient(app, https: false);

        using var health = await publicClient.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("{\"status\":\"ok\"}", await health.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await publicClient.GetAsync("/api/auth/config")).StatusCode);
        using var config = await signedOut.GetAsync("/api/auth/config");
        var configBody = await ReadJsonAsync(config);
        Assert.Equal($"api://{Audience}/access_as_user", configBody.GetProperty("scope").GetString());
        Assert.DoesNotContain(AdminObjectId, configBody.GetRawText());
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.GetAsync("/api/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.GetAsync("/api/auth/session")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(KeysPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync(KeysPath, new { name = "Denied" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.DeleteAsync($"{KeysPath}/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.PostAsJsonAsync(KeysPath, new { name = "No access token" })).StatusCode);
        using var openApi = await publicClient.GetAsync("/openapi/v1.json");
        var paths = (await ReadJsonAsync(openApi)).GetProperty("paths");
        Assert.True(paths.TryGetProperty(StatusPath, out _));
        Assert.True(paths.TryGetProperty(KeysPath, out _));
    }

    /// <summary>Verifies the retired deployment settings are no longer exposed.</summary>
    [Fact]
    public async Task GivenAdmin_WhenCallingRetiredSettingsEndpoints_TheyAreNotFound()
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var admin = CreateClient(app, isAdmin: true);
        using var get = await admin.GetAsync(SettingsPath);
        using var put = await admin.PutAsJsonAsync(SettingsPath, new { timeZone = "UTC" });
        Assert.Equal(HttpStatusCode.NotFound, get.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, put.StatusCode);
        using var openApi = await admin.GetAsync("/openapi/v1.json");
        Assert.False((await ReadJsonAsync(openApi)).GetProperty("paths").TryGetProperty(SettingsPath, out _));
    }

    /// <summary>Rejects signed tokens that belong to another client, tenant, audience, or grant.</summary>
    [Theory]
    [InlineData("tid", "44444444-4444-4444-4444-444444444444")]
    [InlineData("azp", "44444444-4444-4444-4444-444444444444")]
    [InlineData("aud", "44444444-4444-4444-4444-444444444444")]
    [InlineData("scp", null)]
    [InlineData("scp", "other_scope")]
    public async Task GivenIneligibleAdminToken_WhenListingKeys_TheApiRejectsIt(string claim, string? value)
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var client = CreateClient(app);
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateTestToken(
            Guid.Parse(AdminObjectId), claim, value));
        using var response = await client.GetAsync(KeysPath);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>Requires the Entra user object ID; the subject claim alone does not grant access.</summary>
    [Theory]
    [InlineData("44444444-4444-4444-4444-444444444444")]
    [InlineData(null)]
    public async Task GivenTokenWithExpectedSubjectButWrongObjectId_WhenListingKeys_AccessIsForbidden(string? objectId)
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var client = CreateClient(app);
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateTestToken(Guid.Parse(AdminObjectId), "oid", objectId));
        using var response = await client.GetAsync(KeysPath);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    /// <summary>Allows HTTP authentication only when the operator enables the private upstream.</summary>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, "https")]
    public async Task GivenTransportConfiguration_WhenUsingHttp_OnlyPrivateUpstreamEnablesAuthentication(
        bool privateHttpUpstream, string? forwardedScheme)
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"), privateHttpUpstream: privateHttpUpstream);
        using var admin = CreateClient(app, isAdmin: true);
        using var created = await admin.PostAsJsonAsync(KeysPath, new { name = "Proxy test" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var key = (await ReadJsonAsync(created)).GetProperty("key").GetString()!;
        using var upstream = CreateClient(app, https: false);
        if (forwardedScheme is not null)
        {
            upstream.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwardedScheme);
        }
        using var config = await upstream.GetAsync("/api/auth/config");
        Assert.Equal(privateHttpUpstream ? HttpStatusCode.OK : HttpStatusCode.NoContent, config.StatusCode);

        Assert.Equal(privateHttpUpstream ? HttpStatusCode.OK : HttpStatusCode.Unauthorized,
            await SendKeyAsync(upstream, key, StatusPath));
        foreach (var path in new[] { DashboardPath, FeedThermostatsPath, FeedRuntimePath })
        {
            Assert.Equal(privateHttpUpstream ? HttpStatusCode.OK : HttpStatusCode.Unauthorized,
                await SendKeyAsync(upstream, key, path, scheme: "IntegrationKey"));
        }
        upstream.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        using var session = await upstream.GetAsync("/api/auth/session");
        Assert.Equal(privateHttpUpstream ? HttpStatusCode.NoContent : HttpStatusCode.Unauthorized, session.StatusCode);
    }

    /// <summary>Reopens a restored copy rather than reusing the original data directory.</summary>
    [Fact]
    public async Task GivenAnOfflineBackup_WhenRestored_KeysAndMigrationHistorySurvive()
    {
        var data = Path.Combine(_root.FullName, "data");
        var backup = Path.Combine(_root.FullName, "backup");
        var restored = Path.Combine(_root.FullName, "restored");
        string key;
        await using (var app = Start(data))
        {
            using var admin = CreateClient(app, isAdmin: true);
            using var emptyList = await admin.GetAsync(KeysPath);
            Assert.Empty((await ReadJsonAsync(emptyList)).EnumerateArray());
            using var create = await admin.PostAsJsonAsync(KeysPath, new { name = "Survives restore" });
            key = (await ReadJsonAsync(create)).GetProperty("key").GetString()!;
        }

        SqliteConnection.ClearAllPools();
        CopyDirectory(data, backup);
        CopyDirectory(backup, restored);
        var database = Path.Combine(restored, "home-energy.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = database }.ToString();
        await using (var app = Start(restored))
        {
            using var admin = CreateClient(app, isAdmin: true);
            using var anonymous = CreateClient(app);
            using var list = await admin.GetAsync(KeysPath);
            var metadata = Assert.Single((await ReadJsonAsync(list)).EnumerateArray());
            Assert.Equal("Survives restore", metadata.GetProperty("name").GetString());
            Assert.Equal(HttpStatusCode.OK, await SendKeyAsync(anonymous, key, StatusPath));
        }

        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var query = connection.CreateCommand();
        query.CommandText = "SELECT name FROM sqlite_schema WHERE type = 'table' AND name = 'settings';";
        Assert.Null(await query.ExecuteScalarAsync());
        query.CommandText = "SELECT Version FROM SchemaMigrations ORDER BY Version;";
        await using var history = await query.ExecuteReaderAsync();
        Assert.True(await history.ReadAsync());
        Assert.Equal("20270101184140", history.GetString(0));
        Assert.True(await history.ReadAsync());
        Assert.Equal("20270101210000", history.GetString(0));
        Assert.True(await history.ReadAsync());
        Assert.Equal("20270102030000", history.GetString(0));
        Assert.False(await history.ReadAsync());
    }

    [Fact]
    public async Task ThermostatSetupRequiresAdminAndDoesNotEnableCollection()
    {
        const string path = "/api/admin/thermostats";
        await using var app = Start(Path.Combine(_root.FullName, "thermostat-admin"));
        using var anonymous = CreateClient(app);
        using var user = CreateClient(app, isAdmin: false);
        using var admin = CreateClient(app, isAdmin: true);
        using var unauthorized = await anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var forbidden = await user.PutAsJsonAsync($"{path}/account", new { username = "test", password = "test-only" });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var created = await admin.PutAsJsonAsync($"{path}/account", new { username = "test-account", password = "test-only" });
        Assert.Equal(HttpStatusCode.NoContent, created.StatusCode);
        using var enable = await admin.PutAsJsonAsync($"{path}/collection", new { enabled = true });
        Assert.Equal(HttpStatusCode.Conflict, enable.StatusCode);
        using var get = await admin.GetAsync(path);
        var json = await ReadJsonAsync(get);
        Assert.True(json.GetProperty("configured").GetBoolean());
        Assert.False(json.GetProperty("enabled").GetBoolean());
        Assert.DoesNotContain("test-only", json.GetRawText());
        Assert.DoesNotContain("test-account", json.GetRawText());
    }

    /// <summary>Verifies that only administrators see up to three readings per device while collection is enabled.</summary>
    [Fact]
    public async Task GivenThermostatHistory_WhenRequested_ReturnsOnlyThreeLatestSamplesPerDevice()
    {
        const string path = "/api/admin/thermostats/recent-readings";
        var data = Path.Combine(_root.FullName, "thermostat-history");
        await using var app = Start(data, privateHttpUpstream: true);
        using var anonymous = CreateClient(app, https: false);
        using var user = CreateClient(app, isAdmin: false, https: false);
        using var admin = CreateClient(app, isAdmin: true, https: false);
        using var unauthorized = await anonymous.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        using var forbidden = await user.GetAsync(path);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "home-energy.db") }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE thermostat_settings SET enabled = 1 WHERE id = 1;
            INSERT INTO hvac_devices (id, name, account_generation)
                VALUES (1, 'Downstairs', 1), (2, 'Upstairs', 1), (3, 'Workshop', 1), (4, 'Archived', 0);
            INSERT INTO hvac_readings (device_id, observed, temperature, unit, account_generation) VALUES
                (1, 1000, 69, 'F', 1), (1, 4000, 72, 'F', 1), (1, 2000, 70, 'F', 1), (1, 3000, 71, 'F', 1),
                (2, 1000, 20, 'C', 1), (2, 3000, 22, 'C', 1), (2, 2000, 21, 'C', 1), (2, 4000, 23, 'C', 1),
                (1, 5000, 99, 'F', 0), (4, 4000, 99, 'F', 0);
            """;
        await command.ExecuteNonQueryAsync();

        using var enabled = await admin.GetAsync(path);
        Assert.True(enabled.Headers.CacheControl?.NoStore);
        var result = await ReadJsonAsync(enabled);
        Assert.True(result.GetProperty("enabled").GetBoolean());
        Assert.Collection(result.GetProperty("devices").EnumerateArray(),
            device => CheckDevice(device, "Downstairs", 72, 71, 70),
            device => CheckDevice(device, "Upstairs", 23, 22, 21),
            device => CheckDevice(device, "Workshop"));

        using var stop = await admin.PutAsJsonAsync("/api/admin/thermostats/collection", new { enabled = false });
        Assert.Equal(HttpStatusCode.NoContent, stop.StatusCode);
        using var disabled = await admin.GetAsync(path);
        var stopped = await ReadJsonAsync(disabled);
        Assert.False(stopped.GetProperty("enabled").GetBoolean());
        Assert.Empty(stopped.GetProperty("devices").EnumerateArray());

        static void CheckDevice(JsonElement device, string name, params double[] temperatures)
        {
            Assert.Equal(name, device.GetProperty("name").GetString());
            var readings = device.GetProperty("readings").EnumerateArray().ToArray();
            Assert.Equal(temperatures, readings.Select(sample => sample.GetProperty("reading").GetProperty("temperature").GetDouble()));
            Assert.Equal(new long[] { 4000, 3000, 2000 }.Take(temperatures.Length),
                readings.Select(sample => sample.GetProperty("observed").GetDateTimeOffset().ToUnixTimeMilliseconds()));
            Assert.All(readings, sample => Assert.True(sample.GetProperty("stale").GetBoolean()));
        }
    }

    /// <summary>Matches the observations and assertions in HomeApp's HVAC boundary fixture across all views.</summary>
    [Theory]
    [InlineData("daily", 23, 24, "00:00")]
    [InlineData("weekly", 21, 7, "Dec 21")]
    [InlineData("monthly", 1, 31, "Dec 1")]
    public async Task GivenHomeAppObservations_WhenRuntimeReportRequested_MatchesHomeApp(string period, int startDay,
        int bucketCount, string firstLabel)
    {
        const string path = "/api/admin/thermostats/runtime-report";
        var data = Path.Combine(_root.FullName, "runtime-parity");
        await using var app = Start(data, privateHttpUpstream: true, reportZone: "UTC");
        using var admin = CreateClient(app, isAdmin: true, https: false);
        using var anonymous = CreateClient(app, https: false);
        using var user = CreateClient(app, isAdmin: false, https: false);
        using var unauthorized = await anonymous.GetAsync(path);
        using var forbidden = await user.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var start = new DateTimeOffset(2026, 12, startDay, 0, 0, 0, TimeSpan.Zero);
        var bucketMinutes = period == "daily" ? 60 : 1440;
        var boundary = start.AddMinutes(bucketMinutes);
        var end = start.AddMinutes(bucketMinutes * bucketCount);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "home-energy.db") }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO hvac_devices (id, name, account_generation)
                VALUES (1, 'Downstairs', 1), (2, 'Upstairs', 1), (3, 'Archived', 0);
            INSERT INTO hvac_readings (device_id, observed, temperature, unit, outdoor_celsius,
                runtime_start, runtime_activity, account_generation) VALUES
                (1, $first + 180000, 69.8, 'F', NULL, $first - 120000, 1, 1),
                (1, $boundary + 180000, 69.8, 'F', 5, $boundary - 120000, 1, 1),
                (2, $boundary + 180000, 21, 'C', 5, $boundary - 120000, 2, 1),
                (2, $boundary + 480000, 21, 'C', 9, $boundary + 180000, 0, 1),
                (2, $end + 180000, 21, 'C', 12, $end - 120000, 2, 1),
                (3, $boundary + 180000, 50, 'C', 50, $boundary - 120000, 1, 0),
                (1, $boundary + 780000, 50, 'C', 50, NULL, NULL, 0);
            """;
        command.Parameters.AddWithValue("$first", start.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$boundary", boundary.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$end", end.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync();

        using var response = await admin.GetAsync($"{path}?date=2026-12-23&period={period}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var report = await response.Content.ReadFromJsonAsync<HvacReportResponse>();
        Assert.NotNull(report);
        Assert.Equal(bucketCount, report.Buckets.Length);
        Assert.Equal(firstLabel, report.Buckets[0].Label);
        Assert.Collection(report.Devices, downstairs =>
        {
            Assert.Equal("Downstairs", downstairs.Name);
            Assert.Equal(new HvacRuntimeResponse(5, 0, 0), downstairs.Runtime[0]);
            Assert.Equal(new HvacRuntimeResponse(3, 0, 0), downstairs.Runtime[1]);
            Assert.Equal(new HvacRuntimeResponse(8, 0, 0), downstairs.Total);
            Assert.Null(downstairs.Runtime[2]);
            Assert.Equal(21d, downstairs.IndoorCelsius[1]!.Value, precision: 8);
            Assert.Null(downstairs.IndoorCelsius[2]);
        }, upstairs =>
        {
            Assert.Equal("Upstairs", upstairs.Name);
            Assert.Equal(new HvacRuntimeResponse(0, 7, 5), upstairs.Total);
            Assert.Equal(new HvacRuntimeResponse(0, 2, 0), upstairs.Runtime[^1]);
            Assert.Null(upstairs.IndoorCelsius[^1]);
        });
        Assert.Null(report.OutdoorCelsius[0]);
        Assert.Equal(7d, report.OutdoorCelsius[1]);
        Assert.Null(report.OutdoorCelsius[^1]);
    }

    /// <summary>Checks both clock changes, missing history, input validation, and OpenAPI metadata.</summary>
    [Theory]
    [InlineData("2026-03-08", 23, "01:00", "03:00")]
    [InlineData("2026-11-01", 25, "01:00 -05:00", "01:00 -06:00")]
    public async Task GivenChicagoClockChange_WhenEmptyReportRequested_UsesLocalHours(string date, int count,
        string secondLabel, string thirdLabel)
    {
        const string path = "/api/admin/thermostats/runtime-report";
        await using var app = Start(Path.Combine(_root.FullName, "empty-report"), privateHttpUpstream: true,
            reportZone: "America/Chicago");
        using var admin = CreateClient(app, isAdmin: true, https: false);
        using var response = await admin.GetAsync($"{path}?date={date}");
        var report = await response.Content.ReadFromJsonAsync<HvacReportResponse>();
        Assert.NotNull(report);
        Assert.Equal("America/Chicago", report.TimeZone);
        Assert.Equal(count, report.Buckets.Length);
        Assert.Equal(secondLabel, report.Buckets[1].Label);
        Assert.Equal(thirdLabel, report.Buckets[2].Label);
        Assert.Empty(report.Devices);
        Assert.All(report.OutdoorCelsius, value => Assert.Null(value));
        using var invalidDate = await admin.GetAsync($"{path}?date=2026-02-30");
        using var invalidPeriod = await admin.GetAsync($"{path}?period=yearly");
        Assert.Equal(HttpStatusCode.BadRequest, invalidDate.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, invalidPeriod.StatusCode);
        using var openApi = await admin.GetAsync("/openapi/v1.json");
        Assert.True((await ReadJsonAsync(openApi)).GetProperty("paths").TryGetProperty(path, out _));
    }

    /// <summary>Verifies that a half-hour jump does not shift later buckets off the home clock.</summary>
    [Fact]
    public void GivenLordHoweClockChange_WhenReportingByHour_UsesPartialAndWholeLocalHours()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Australia/Lord_Howe");
        var window = HvacReportWindow.Create(new DateOnly(2026, 10, 4), HvacPeriod.Daily, zone);
        var sample = new DateTimeOffset(2026, 10, 3, 16, 15, 0, TimeSpan.Zero);

        Assert.Equal(new HvacBucketResponse("02:30", 30), window.Buckets[2]);
        Assert.Equal(new HvacBucketResponse("03:00", 60), window.Buckets[window.Segments[window.FindSegment(sample)].Bucket]);
        Assert.Equal(23.5 * 60, window.Buckets.Sum(bucket => bucket.Minutes));
    }

    /// <summary>Verifies that runtime and temperatures follow the local date during a rollback across midnight.</summary>
    [Fact]
    public async Task GivenRollbackAcrossMidnight_WhenReporting_AggregatesEachSliceOnItsLocalDate()
    {
        const string path = "/api/admin/thermostats/runtime-report";
        var data = Path.Combine(_root.FullName, "midnight-rollback");
        await using var app = Start(data, privateHttpUpstream: true, reportZone: "America/St_Johns");
        using var admin = CreateClient(app, isAdmin: true, https: false);
        var connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "home-energy.db") }.ToString();
        await using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO hvac_devices (id, name, account_generation) VALUES (1, 'Downstairs', 1);
            INSERT INTO hvac_readings (device_id, observed, temperature, unit, outdoor_celsius,
                runtime_start, runtime_activity, account_generation) VALUES
                (1, $midnight + 30000, 20, 'C', 5, $midnight - 30000, 1, 1),
                (1, $midnight + 150000, 30, 'C', 10, $midnight + 30000, 1, 1);
            """;
        var midnight = new DateTimeOffset(2009, 11, 1, 2, 30, 0, TimeSpan.Zero);
        command.Parameters.AddWithValue("$midnight", midnight.ToUnixTimeMilliseconds());
        await command.ExecuteNonQueryAsync();

        var daily = await admin.GetFromJsonAsync<HvacReportResponse>($"{path}?date=2009-11-01");
        Assert.NotNull(daily);
        Assert.Equal(new HvacBucketResponse("00:00 -02:30", 1), daily.Buckets[0]);
        Assert.Equal(new HvacBucketResponse("00:00 -03:30", 60), daily.Buckets[1]);
        Assert.Equal(new HvacRuntimeResponse(1, 0, 0), Assert.Single(daily.Devices).Total);
        Assert.Null(daily.Devices[0].Runtime[1]);
        Assert.Null(daily.Devices[0].IndoorCelsius[1]);
        Assert.Null(daily.OutdoorCelsius[1]);
        Assert.Equal(20d, daily.Devices[0].IndoorCelsius[0]);
        Assert.Equal(5d, daily.OutdoorCelsius[0]);

        var weekly = await admin.GetFromJsonAsync<HvacReportResponse>($"{path}?date=2009-11-01&period=weekly");
        Assert.NotNull(weekly);
        CheckDay(weekly, "Oct 31", 1499, 2, 30, 10);
        CheckDay(weekly, "Nov 1", 1441, 1, 20, 5);
        var monthly = await admin.GetFromJsonAsync<HvacReportResponse>($"{path}?date=2009-10-31&period=monthly");
        Assert.NotNull(monthly);
        CheckDay(monthly, "Oct 31", 1499, 2, 30, 10);
        Assert.Equal(new HvacRuntimeResponse(2, 0, 0), Assert.Single(monthly.Devices).Total);

        static void CheckDay(HvacReportResponse report, string label, double minutes, double heating, double indoor,
            double outdoor)
        {
            var index = Array.IndexOf(report.Buckets, new HvacBucketResponse(label, minutes));
            Assert.InRange(index, 0, report.Buckets.Length - 1);
            var device = Assert.Single(report.Devices);
            Assert.Equal(new HvacRuntimeResponse(heating, 0, 0), device.Runtime[index]);
            Assert.Equal(indoor, device.IndoorCelsius[index]);
            Assert.Equal(outdoor, report.OutdoorCelsius[index]);
        }
    }

    /// <summary>Verifies that a date-line change does not move report buckets into a nonexistent day.</summary>
    [ApiaDateLineFact]
    public async Task GivenSkippedCalendarDate_WhenDailyReportsRequested_DoesNotBorrowHours()
    {
        const string path = "/api/admin/thermostats/runtime-report";
        await using var app = Start(Path.Combine(_root.FullName, "apia-date-line"), privateHttpUpstream: true,
            reportZone: "Pacific/Apia");
        using var admin = CreateClient(app, isAdmin: true, https: false);

        var before = await admin.GetFromJsonAsync<HvacReportResponse>($"{path}?date=2011-12-29");
        var skipped = await admin.GetFromJsonAsync<HvacReportResponse>($"{path}?date=2011-12-30");
        var after = await admin.GetFromJsonAsync<HvacReportResponse>($"{path}?date=2011-12-31");
        Assert.NotNull(before);
        Assert.NotNull(skipped);
        Assert.NotNull(after);
        Assert.Equal(24, before.Buckets.Length);
        Assert.Equal("23:00", before.Buckets[^1].Label);
        Assert.Empty(skipped.Buckets);
        Assert.Equal(24, after.Buckets.Length);
        Assert.Equal("00:00", after.Buckets[0].Label);
    }

    private sealed class ApiaDateLineFactAttribute : FactAttribute
    {
        public ApiaDateLineFactAttribute()
        {
            var transition = new DateTimeOffset(2011, 12, 30, 10, 0, 0, TimeSpan.Zero);
            if (!TimeZoneInfo.TryFindSystemTimeZoneById("Pacific/Apia", out var zone) ||
                TimeZoneInfo.ConvertTime(transition, zone).Day != 31 ||
                TimeZoneInfo.ConvertTime(transition.AddMinutes(-1), zone).Day != 29)
                Skip = "The system time-zone database does not contain Apia's 2011 date-line change.";
        }
    }

    /// <summary>Verifies ZIP validation, exact US matches, and administrator-only lookup without saving.</summary>
    [Fact]
    public async Task GivenWeatherZipLookup_WhenRequested_ReturnsOnlyExactUsMatchesWithoutSaving()
    {
        const string path = "/api/admin/thermostats";
        var provider = new ZipLookupHandler();
        await using var app = Start(Path.Combine(_root.FullName, "weather-location"), privateHttpUpstream: true,
            zipLookupHandler: provider);
        using var admin = CreateClient(app, isAdmin: true, https: false);
        using var user = CreateClient(app, isAdmin: false, https: false);
        using var forbidden = await user.GetAsync($"{path}/weather-locations?zip=02108");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var invalid = await admin.GetAsync($"{path}/weather-locations?zip=2108");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Empty(provider.Queries);

        using var found = await admin.GetAsync($"{path}/weather-locations?zip=02108");
        Assert.Equal(HttpStatusCode.OK, found.StatusCode);
        Assert.Equal("?name=02108&countryCode=US&count=100", Assert.Single(provider.Queries));
        var match = Assert.Single((await ReadJsonAsync(found)).EnumerateArray());
        Assert.Equal("Boston", match.GetProperty("city").GetString());
        Assert.Equal("Massachusetts", match.GetProperty("state").GetString());
        Assert.Equal(42.36, match.GetProperty("latitude").GetDouble());
        Assert.Equal(-71.06, match.GetProperty("longitude").GetDouble());

        using var missing = await admin.GetAsync($"{path}/weather-locations?zip=00000");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        using var status = await admin.GetAsync(path);
        Assert.Equal(JsonValueKind.Null, (await ReadJsonAsync(status)).GetProperty("latitude").ValueKind);
    }

    private sealed class ZipLookupHandler : HttpMessageHandler
    {
        internal List<string> Queries { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Queries.Add(request.RequestUri!.Query);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {"results":[
                        {"name":"Boston","admin1":"Massachusetts","country_code":"US","postcodes":["02108"],"latitude":42.36,"longitude":-71.06},
                        {"name":"Partial","admin1":"Massachusetts","country_code":"US","postcodes":["021080"],"latitude":42.36,"longitude":-71.06},
                        {"name":"Foreign","admin1":"Ontario","country_code":"CA","postcodes":["02108"],"latitude":45.0,"longitude":-75.0}
                    ]}
                    """, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    /// <summary>Verifies discovery starts the hosted poller only when it finds devices, without deployment configuration.</summary>
    [Theory]
    [InlineData(false, false, HttpStatusCode.OK, true)]
    [InlineData(true, false, HttpStatusCode.OK, false)]
    [InlineData(false, true, HttpStatusCode.BadGateway, false)]
    public async Task GivenSavedAccount_WhenTested_StartsCollectionOnlyAfterSuccessfulDiscovery(
        bool noDevices, bool providerUnavailable, HttpStatusCode expectedStatus, bool starts)
    {
        const string path = "/api/admin/thermostats";
        var provider = new ThermostatCollectorTests.Provider { NoDevices = noDevices, ProviderUnavailable = providerUnavailable };
        var clock = new ThermostatCollectorTests.TestClock();
        await using var app = Start(Path.Combine(_root.FullName, "thermostat-test"), privateHttpUpstream: true,
            thermostatProvider: provider, clock: clock);
        using var admin = CreateClient(app, isAdmin: true, https: false);
        using var account = await admin.PutAsJsonAsync($"{path}/account", new { username = "test", password = "test-only" });
        Assert.Equal(HttpStatusCode.NoContent, account.StatusCode);
        using var before = await admin.GetAsync(path);
        Assert.False((await ReadJsonAsync(before)).GetProperty("enabled").GetBoolean());
        using var bypass = await admin.PutAsJsonAsync($"{path}/collection", new { enabled = true });
        Assert.Equal(HttpStatusCode.Conflict, bypass.StatusCode);

        using var test = await admin.PostAsync($"{path}/test", null);
        Assert.Equal(expectedStatus, test.StatusCode);
        if (expectedStatus == HttpStatusCode.OK)
            Assert.Equal(noDevices ? 0 : 2, (await ReadJsonAsync(test)).GetArrayLength());
        using var after = await admin.GetAsync(path);
        Assert.Equal(starts, (await ReadJsonAsync(after)).GetProperty("enabled").GetBoolean());
        if (!starts)
            return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (true)
        {
            using var status = await admin.GetAsync(path, deadline.Token);
            var readings = (await ReadJsonAsync(status)).GetProperty("devices");
            if (readings.GetArrayLength() == 2 && readings.EnumerateArray().All(device => !device.GetProperty("stale").GetBoolean()))
                break;
            await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
        }

        clock.Advance(ThermostatCollector.Freshness);
        using var atLimit = await admin.GetAsync($"{path}/recent-readings");
        Assert.All((await ReadJsonAsync(atLimit)).GetProperty("devices").EnumerateArray(), device =>
            Assert.False(Assert.Single(device.GetProperty("readings").EnumerateArray()).GetProperty("stale").GetBoolean()));

        clock.Advance(TimeSpan.FromMilliseconds(1));
        using var pastLimit = await admin.GetAsync($"{path}/recent-readings");
        Assert.All((await ReadJsonAsync(pastLimit)).GetProperty("devices").EnumerateArray(), device =>
            Assert.True(Assert.Single(device.GetProperty("readings").EnumerateArray()).GetProperty("stale").GetBoolean()));

        var collector = app.Services.GetRequiredService<ThermostatCollector>();
        await collector.PollAsync(deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        provider.Partial = true;
        await collector.PollAsync(deadline.Token);
        using var partial = await admin.GetAsync($"{path}/recent-readings");
        var current = await ReadJsonAsync(partial);
        Assert.Equal(ThermostatCollector.ProviderError, current.GetProperty("error").GetString());
        var devices = current.GetProperty("devices").EnumerateArray().ToArray();
        Assert.False(devices.Single(device => device.GetProperty("id").GetInt64() == 1)
            .GetProperty("readings")[0].GetProperty("stale").GetBoolean());
        Assert.True(devices.Single(device => device.GetProperty("id").GetInt64() == 2)
            .GetProperty("readings")[0].GetProperty("stale").GetBoolean());

        using var stopped = await admin.PutAsJsonAsync($"{path}/collection", new { enabled = false });
        Assert.Equal(HttpStatusCode.NoContent, stopped.StatusCode);
        using var final = await admin.GetAsync(path);
        Assert.False((await ReadJsonAsync(final)).GetProperty("enabled").GetBoolean());
    }

    /// <summary>Verifies the polling contract with no observations, valid observations, and a partial poll.</summary>
    [Fact]
    public async Task GivenThermostatCollection_WhenFeedIsPolled_ReportsFreshnessAndOnlyCoveredRuntime()
    {
        const string adminPath = "/api/admin/thermostats";
        var provider = new ThermostatCollectorTests.Provider();
        var clock = new ThermostatCollectorTests.TestClock();
        await using var app = Start(Path.Combine(_root.FullName, "feed-data"), thermostatProvider: provider,
            clock: clock, reportZone: "America/Chicago");
        using var admin = CreateClient(app, isAdmin: true);
        using var created = await admin.PostAsJsonAsync(KeysPath, new { name = "HomeApp feed" });
        using var client = CreateClient(app);
        client.DefaultRequestHeaders.Authorization = new("IntegrationKey",
            (await ReadJsonAsync(created)).GetProperty("key").GetString());
        var empty = await client.GetFromJsonAsync<EnergyDashboardResponse>(DashboardPath);
        Assert.NotNull(empty);
        Assert.False(empty.Thermostats.Enabled);
        Assert.Empty(empty.Thermostats.Devices);
        Assert.Empty(empty.Runtime.Devices);
        Assert.Equal(new DateOnly(1969, 12, 31), empty.Runtime.Date);
        Assert.Equal("America/Chicago", empty.Runtime.TimeZone);

        using var account = await admin.PutAsJsonAsync($"{adminPath}/account", new { username = "test", password = "test-only" });
        Assert.Equal(HttpStatusCode.NoContent, account.StatusCode);
        using var discovery = await admin.PostAsync($"{adminPath}/test", null);
        Assert.Equal(HttpStatusCode.OK, discovery.StatusCode);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        EnergyThermostatsResponse? first;
        do
        {
            first = await client.GetFromJsonAsync<EnergyThermostatsResponse>(FeedThermostatsPath, deadline.Token);
            if (first?.Devices is [{ Latest.Stale: false }, { Latest.Stale: false }])
                break;
            await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
        } while (true);

        Assert.True(first.Enabled);
        Assert.Equal(new EnergyObservationResponse(DateTimeOffset.UnixEpoch, 68, "F", 40, "Heat", "Heating", null, false),
            first.Devices[0].Latest);
        var firstRuntime = await client.GetFromJsonAsync<EnergyRuntimeResponse>(FeedRuntimePath, deadline.Token);
        Assert.NotNull(firstRuntime);
        Assert.Equal(2, firstRuntime.Devices.Length);
        Assert.All(firstRuntime.Devices, device => Assert.Null(device.Total));

        var collector = app.Services.GetRequiredService<ThermostatCollector>();
        clock.Advance();
        await collector.PollAsync(deadline.Token);
        provider.Partial = true;
        clock.Advance(TimeSpan.FromSeconds(1));
        await collector.PollAsync(deadline.Token);
        var dashboard = await client.GetFromJsonAsync<EnergyDashboardResponse>(DashboardPath, deadline.Token);
        Assert.NotNull(dashboard);
        Assert.Equal(clock.GetUtcNow(), dashboard.GeneratedAt);
        Assert.Equal(dashboard.GeneratedAt, dashboard.Thermostats.GeneratedAt);
        Assert.Equal(dashboard.GeneratedAt, dashboard.Runtime.GeneratedAt);
        Assert.Equal(ThermostatCollector.ProviderError, dashboard.Thermostats.Error);
        Assert.Equal(new EnergyObservationResponse(clock.GetUtcNow(), 69, "F", null, null, null, null, false),
            dashboard.Thermostats.Devices[0].Latest);
        Assert.True(dashboard.Thermostats.Devices[1].Latest?.Stale);
        Assert.Equal(clock.GetUtcNow().AddSeconds(-1), dashboard.Thermostats.Devices[1].Latest?.Observed);
        Assert.Equal(2, dashboard.Runtime.Devices.Length);
        Assert.All(dashboard.Runtime.Devices, device => Assert.Equal(new HvacRuntimeResponse(5, 0, 0), device.Total));

        using var stopped = await admin.PutAsJsonAsync($"{adminPath}/collection", new { enabled = false });
        Assert.Equal(HttpStatusCode.NoContent, stopped.StatusCode);
        var disabled = await client.GetFromJsonAsync<EnergyDashboardResponse>(DashboardPath, deadline.Token);
        Assert.NotNull(disabled);
        Assert.False(disabled.Thermostats.Enabled);
        Assert.Empty(disabled.Thermostats.Devices);
        Assert.Equal(dashboard.Runtime.Devices, disabled.Runtime.Devices);
    }

    /// <summary>Verifies that a dashboard read overlapping a settings change returns Problem Details.</summary>
    [Fact]
    public async Task GivenSettingsChangeDuringRuntimeRead_WhenDashboardRequested_ReturnsConflict()
    {
        var reports = new PausedHvacReports();
        await using var app = Start(Path.Combine(_root.FullName, "feed-conflict"), reports: reports);
        using var admin = CreateClient(app, isAdmin: true);
        using var created = await admin.PostAsJsonAsync(KeysPath, new { name = "HomeApp feed" });
        using var client = CreateClient(app);
        client.DefaultRequestHeaders.Authorization = new("IntegrationKey",
            (await ReadJsonAsync(created)).GetProperty("key").GetString());

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var dashboard = client.GetAsync(DashboardPath, deadline.Token);
        try
        {
            await reports.Started.Task.WaitAsync(deadline.Token);
            using var changed = await admin.PutAsJsonAsync("/api/admin/thermostats/account",
                new { username = "test", password = "test-only" }, deadline.Token);
            Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        }
        finally
        {
            reports.Resume.SetResult();
        }

        using var response = await dashboard;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(deadline.Token);
        Assert.Equal(409, problem.GetProperty("status").GetInt32());
        Assert.Equal("Thermostat settings changed while reading the dashboard. Retry the request.",
            problem.GetProperty("detail").GetString());
    }

    private sealed class PausedHvacReports : IHvacReports
    {
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc/>
        public async Task<HvacReportResponse> ReadAsync(DateOnly date, HvacPeriod period, TimeZoneInfo zone,
            CancellationToken cancellationToken)
        {
            Started.SetResult();
            await Resume.Task.WaitAsync(cancellationToken);
            return new(date, zone.Id, [], [], []);
        }
    }

    /// <summary>Verifies the feed routes are documented in the development OpenAPI document.</summary>
    [Fact]
    public async Task GivenDevelopmentHost_WhenReadingOpenApi_IncludesAllFeedRoutes()
    {
        await using var app = Start(Path.Combine(_root.FullName, "feed-openapi"));
        using var client = CreateClient(app);
        using var openApi = await client.GetAsync("/openapi/v1.json");
        var paths = (await ReadJsonAsync(openApi)).GetProperty("paths");
        foreach (var path in new[] { DashboardPath, FeedThermostatsPath, FeedRuntimePath })
        {
            var responses = paths.GetProperty(path).GetProperty("get").GetProperty("responses");
            Assert.True(responses.TryGetProperty("200", out _));
            Assert.True(responses.TryGetProperty("401", out _));
        }
    }

    /// <summary>Verifies the migrations can be rolled back in reverse order and reapplied.</summary>
    [Fact]
    public async Task GivenMigrations_WhenRolledBackInReverseOrder_StartupReappliesThem()
    {
        var data = Path.Combine(_root.FullName, "data");
        await using (var app = Start(data))
        {
            using var admin = CreateClient(app, isAdmin: true);
            using var create = await admin.PostAsJsonAsync(KeysPath, new { name = "Removed by rollback" });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        }

        var connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(data, "home-energy.db") }.ToString();
        await using (var connection = new SqliteConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var transaction = connection.BeginTransaction();
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            foreach (var version in new[] { "20270102030000", "20270101210000", "20270101184140" })
            {
                command.CommandText = await File.ReadAllTextAsync(
                    Path.Combine(AppContext.BaseDirectory, "database", version, "rollback.sql"));
                await command.ExecuteNonQueryAsync();
            }
            await transaction.CommitAsync();
        }

        await using var restarted = Start(data);
        using var client = CreateClient(restarted, isAdmin: true);
        using var list = await client.GetAsync(KeysPath);
        Assert.Empty((await ReadJsonAsync(list)).EnumerateArray());
    }

    private WebApplicationFactory<Program> Start(string storagePath, string? webRoot = null, bool privateHttpUpstream = false,
        ThermostatCollectorTests.Provider? thermostatProvider = null, HttpMessageHandler? zipLookupHandler = null,
        TimeProvider? clock = null, string? reportZone = null, IHvacReports? reports = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Storage:Directory"] = storagePath,
            ["Entra:TenantId"] = Tenant,
            ["Entra:ClientId"] = Spa,
            ["Entra:ApiClientId"] = Audience,
            ["Entra:AllowedUserObjectId"] = AdminObjectId,
        };
        if (privateHttpUpstream)
        {
            settings["ReverseProxy:PrivateHttpUpstream"] = "true";
        }
        if (reportZone is not null)
            settings["Thermostats:HomeTimeZone"] = reportZone;

        var app = new HomeEnergyFactory(settings).WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            if (webRoot is not null)
            {
                builder.UseWebRoot(webRoot);
            }
            builder.ConfigureServices(services =>
            {
                if (thermostatProvider is not null)
                    services.AddSingleton<Func<TccClient>>(() => new TccClient(thermostatProvider.CreateClient("tcc")));
                if (zipLookupHandler is not null)
                    services.AddHttpClient(nameof(IWeatherZipLookup)).ConfigurePrimaryHttpMessageHandler(() => zipLookupHandler);
                if (clock is not null)
                    services.AddSingleton(clock);
                if (reports is not null)
                    services.AddSingleton(reports);
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.Configuration = new OpenIdConnectConfiguration
                    {
                        Issuer = Issuer,
                        SigningKeys = { new X509SecurityKey(_certificate) },
                    });
            });
        });
        app.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(_certificate));
        });
        return app;
    }

    private HttpClient CreateClient(WebApplicationFactory<Program> app, bool? isAdmin = null, bool https = true)
    {
        var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        var scheme = https ? "https" : "http";
        var address = addresses.Addresses.Select(item => new Uri(item)).Single(item => item.Scheme == scheme);
        var fingerprint = _certificate.GetCertHashString(HashAlgorithmName.SHA256);
        var client = new HttpClient(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
                certificate?.GetCertHashString(HashAlgorithmName.SHA256) == fingerprint,
        }) { BaseAddress = address };

        if (isAdmin is not null)
        {
            var subject = isAdmin.Value ? Guid.Parse(AdminObjectId) : Guid.NewGuid();
            client.DefaultRequestHeaders.Authorization = new("Bearer", CreateTestToken(subject));
        }

        return client;
    }

    private string CreateTestToken(Guid subject, string? claim = null, string? value = null,
        string? nonce = null)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = subject.ToString("D"),
            ["oid"] = subject.ToString("D"),
            ["tid"] = Tenant,
        };
        if (nonce is null)
        {
            claims["scp"] = "access_as_user";
            claims["azp"] = Spa;
        }
        else
        {
            claims["nonce"] = nonce;
        }
        if (claim is not null && claim != "aud")
        {
            if (value is null)
            {
                claims.Remove(claim);
            }
            else
            {
                claims[claim] = value;
            }
        }

        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Claims = claims,
            Issuer = Issuer,
            Audience = claim == "aud" ? value : nonce is null ? Audience : Spa,
            Expires = DateTime.UtcNow.AddMinutes(10),
            SigningCredentials = new SigningCredentials(new X509SecurityKey(_certificate), SecurityAlgorithms.RsaSha256),
        });
    }

    private static async Task<HttpStatusCode> SendKeyAsync(HttpClient client, string key, string path, bool pretendHttps = false,
        string scheme = "Bearer")
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme, key);
        if (pretendHttps)
        {
            request.Headers.Add("X-Forwarded-Proto", "https");
        }

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static void CopyDirectory(string source, string destination)
    {
        Directory.CreateDirectory(destination);
        foreach (var file in Directory.EnumerateFiles(source))
        {
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (var directory in Directory.EnumerateDirectories(source))
        {
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }
    }

    private sealed class HomeEnergyFactory(Dictionary<string, string?> settings) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(settings));
            return base.CreateHost(builder);
        }
    }
}
