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
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var path = Path.Combine(_root.FullName, "protection.pfx");
        File.WriteAllBytes(path, generated.Export(X509ContentType.Pfx, "test-password"));
        _certificate = X509CertificateLoader.LoadPkcs12FromFile(path, "test-password");
        File.WriteAllText(Path.Combine(_root.FullName, "password"), "test-password");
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
    public async Task GivenNonAdminOrMissingAccessToken_WhenManagingSettings_RequestsAreDenied()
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
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(SettingsPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync(SettingsPath, new { timeZone = "UTC" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(KeysPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync(KeysPath, new { name = "Denied" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.DeleteAsync($"{KeysPath}/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedOut.PostAsJsonAsync(KeysPath, new { name = "No access token" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(SettingsPath, new { timeZone = "Mars/Olympus" })).StatusCode);
        using var openApi = await publicClient.GetAsync("/openapi/v1.json");
        var paths = (await ReadJsonAsync(openApi)).GetProperty("paths");
        Assert.True(paths.TryGetProperty(StatusPath, out _));
        Assert.True(paths.TryGetProperty(KeysPath, out _));
    }

    /// <summary>Rejects signed tokens that belong to another client, tenant, audience, or grant.</summary>
    [Theory]
    [InlineData("tid", "44444444-4444-4444-4444-444444444444")]
    [InlineData("azp", "44444444-4444-4444-4444-444444444444")]
    [InlineData("aud", "44444444-4444-4444-4444-444444444444")]
    [InlineData("scp", null)]
    [InlineData("scp", "other_scope")]
    public async Task GivenIneligibleAdminToken_WhenManagingSettings_TheApiRejectsIt(string claim, string? value)
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var client = CreateClient(app);
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateTestToken(
            Guid.Parse(AdminObjectId), claim, value));
        using var response = await client.GetAsync(SettingsPath);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>Requires the Entra user object ID; the subject claim alone does not grant access.</summary>
    [Theory]
    [InlineData("44444444-4444-4444-4444-444444444444")]
    [InlineData(null)]
    public async Task GivenTokenWithExpectedSubjectButWrongObjectId_WhenManagingSettings_AccessIsForbidden(string? objectId)
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var client = CreateClient(app);
        client.DefaultRequestHeaders.Authorization = new("Bearer", CreateTestToken(Guid.Parse(AdminObjectId), "oid", objectId));
        using var response = await client.GetAsync(SettingsPath);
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
        upstream.DefaultRequestHeaders.Authorization = admin.DefaultRequestHeaders.Authorization;
        using var session = await upstream.GetAsync("/api/auth/session");
        Assert.Equal(privateHttpUpstream ? HttpStatusCode.NoContent : HttpStatusCode.Unauthorized, session.StatusCode);
    }

    /// <summary>Reopens a restored copy rather than reusing the original data directory.</summary>
    [Fact]
    public async Task GivenAnOfflineBackup_WhenRestored_SettingsAndKeyDataSurvive()
    {
        var data = Path.Combine(_root.FullName, "data");
        var backup = Path.Combine(_root.FullName, "backup");
        var restored = Path.Combine(_root.FullName, "restored");
        const string providerSecret = "a-provider-secret-for-this-test";
        string key;
        await using (var app = Start(data))
        {
            using var admin = CreateClient(app, isAdmin: true);
            using var initial = await admin.GetAsync(SettingsPath);
            var defaults = await ReadJsonAsync(initial);
            Assert.Equal("UTC", defaults.GetProperty("timeZone").GetString());
            Assert.False(defaults.GetProperty("providerSecretConfigured").GetBoolean());
            using var emptyList = await admin.GetAsync(KeysPath);
            Assert.Empty((await ReadJsonAsync(emptyList)).EnumerateArray());

            using var save = await admin.PutAsJsonAsync(SettingsPath, new { timeZone = "America/Chicago", providerSecret });
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);
            Assert.DoesNotContain(providerSecret, await save.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            using var create = await admin.PostAsJsonAsync(KeysPath, new { name = "Survives restore" });
            key = (await ReadJsonAsync(create)).GetProperty("key").GetString()!;
        }

        SqliteConnection.ClearAllPools();
        CopyDirectory(data, backup);
        CopyDirectory(backup, restored);
        Assert.DoesNotContain(providerSecret,
            System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(restored, "home-energy.db"))), StringComparison.Ordinal);
        var keyFiles = Directory.GetFiles(Path.Combine(restored, "keys"), "*.xml");
        Assert.NotEmpty(keyFiles);
        Assert.All(keyFiles,
            file => Assert.Contains("encryptedSecret", File.ReadAllText(file), StringComparison.Ordinal));

        await using (var app = Start(restored))
        {
            using var admin = CreateClient(app, isAdmin: true);
            using var anonymous = CreateClient(app);
            using var response = await admin.GetAsync(SettingsPath);
            var settings = await ReadJsonAsync(response);
            Assert.Equal("America/Chicago", settings.GetProperty("timeZone").GetString());
            Assert.True(settings.GetProperty("providerSecretConfigured").GetBoolean());
            Assert.Equal(HttpStatusCode.OK, await SendKeyAsync(anonymous, key, StatusPath));
            using var retain = await admin.PutAsJsonAsync(SettingsPath, new { timeZone = "UTC" });
            Assert.True((await ReadJsonAsync(retain)).GetProperty("providerSecretConfigured").GetBoolean());
            using var clear = await admin.PutAsJsonAsync(SettingsPath, new { timeZone = "America/Chicago", providerSecret = "" });
            Assert.False((await ReadJsonAsync(clear)).GetProperty("providerSecretConfigured").GetBoolean());
        }
    }

    private WebApplicationFactory<Program> Start(string storagePath, string? webRoot = null, bool privateHttpUpstream = false)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Storage:Directory"] = storagePath,
            ["Storage:ProtectionCertificatePath"] = Path.Combine(_root.FullName, "protection.pfx"),
            ["Storage:ProtectionCertificatePasswordFile"] = Path.Combine(_root.FullName, "password"),
            ["Entra:TenantId"] = Tenant,
            ["Entra:ClientId"] = Spa,
            ["Entra:ApiClientId"] = Audience,
            ["Entra:AllowedUserObjectId"] = AdminObjectId,
        };
        if (privateHttpUpstream)
        {
            settings["ReverseProxy:PrivateHttpUpstream"] = "true";
        }

        var app = new HomeEnergyFactory(settings).WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            if (webRoot is not null)
            {
                builder.UseWebRoot(webRoot);
            }
            builder.ConfigureServices(services =>
                services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
                    options.Configuration = new OpenIdConnectConfiguration
                    {
                        Issuer = Issuer,
                        SigningKeys = { new X509SecurityKey(_certificate) },
                    }));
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

    private static async Task<HttpStatusCode> SendKeyAsync(HttpClient client, string key, string path, bool pretendHttps = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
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
