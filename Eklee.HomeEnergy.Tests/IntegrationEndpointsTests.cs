namespace Eklee.HomeEnergy.Tests;

using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Xunit;

/// <summary>Exercises the real endpoint, transport, authorization, and persistence configuration.</summary>
public sealed partial class IntegrationEndpointsTests : IDisposable
{
    private const string KeysPath = "/api/admin/integration-keys";
    private const string SettingsPath = "/api/admin/settings";
    private const string StatusPath = "/api/integration/status";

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
        File.WriteAllText(Path.Combine(_root.FullName, "entra-secret"), "unused-test-secret");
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
        await AddCsrfTokenAsync(admin);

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

    /// <summary>Checks authorization and CSRF independently of client navigation.</summary>
    [Fact]
    public async Task GivenNonAdminOrMissingRequestToken_WhenManagingSettings_RequestsAreDenied()
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"));
        using var user = CreateClient(app, isAdmin: false);
        using var admin = CreateClient(app, isAdmin: true);
        using var signedOut = CreateClient(app);
        using var publicClient = CreateClient(app, https: false);
        await AddCsrfTokenAsync(user);

        using var health = await publicClient.GetAsync("/api/health");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        Assert.Equal("{\"status\":\"ok\"}", await health.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await publicClient.GetAsync("/api/auth/login")).StatusCode);
        using var challenge = await signedOut.GetAsync("/api/auth/login");
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        Assert.Equal("login.microsoftonline.com", challenge.Headers.Location?.Host);
        Assert.Contains("code_challenge_method=S256", challenge.Headers.Location?.Query);
        Assert.Contains(Uri.EscapeDataString(new Uri(signedOut.BaseAddress!, "signin-oidc").AbsoluteUri), challenge.Headers.Location?.Query);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(SettingsPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync(SettingsPath, new { timeZone = "UTC" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(KeysPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync(KeysPath, new { name = "Denied" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.DeleteAsync($"{KeysPath}/{Guid.NewGuid()}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(KeysPath, new { name = "No CSRF token" })).StatusCode);
        await AddCsrfTokenAsync(admin);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(SettingsPath, new { timeZone = "Mars/Olympus" })).StatusCode);
        using var openApi = await publicClient.GetAsync("/openapi/v1.json");
        var paths = (await ReadJsonAsync(openApi)).GetProperty("paths");
        Assert.True(paths.TryGetProperty(StatusPath, out _));
        Assert.True(paths.TryGetProperty(KeysPath, out _));
    }

    /// <summary>Accepts forwarded HTTPS only from the configured socket peer.</summary>
    [Theory]
    [InlineData("127.0.0.1", "https", true)]
    [InlineData("127.0.0.2", "https", false)]
    [InlineData("127.0.0.1", "http", false)]
    [InlineData("127.0.0.1", "https, https", false)]
    public async Task GivenProxyConfiguration_WhenUsingHttp_OnlyTrustedHttpsEnablesAuthentication(
        string proxyAddress, string forwardedScheme, bool secure)
    {
        await using var app = Start(Path.Combine(_root.FullName, "data"), proxyAddress: proxyAddress);
        using var admin = CreateClient(app, isAdmin: true);
        await AddCsrfTokenAsync(admin);
        using var created = await admin.PostAsJsonAsync(KeysPath, new { name = "Proxy test" });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var key = (await ReadJsonAsync(created)).GetProperty("key").GetString()!;
        using var upstream = CreateClient(app, https: false);
        upstream.DefaultRequestHeaders.Add("X-Forwarded-Proto", forwardedScheme);
        upstream.DefaultRequestHeaders.Add("X-Forwarded-Host", "ignored.example.com");

        using var challenge = await upstream.GetAsync("/api/auth/login");
        Assert.Equal(secure ? HttpStatusCode.Redirect : HttpStatusCode.Forbidden, challenge.StatusCode);
        if (secure)
        {
            var callback = new UriBuilder(upstream.BaseAddress!) { Scheme = "https", Path = "/signin-oidc" };
            Assert.Contains(Uri.EscapeDataString(callback.Uri.AbsoluteUri), challenge.Headers.Location?.Query);
        }

        Assert.Equal(secure ? HttpStatusCode.OK : HttpStatusCode.Unauthorized,
            await SendKeyAsync(upstream, key, StatusPath));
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
            await AddCsrfTokenAsync(admin);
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
            await AddCsrfTokenAsync(admin);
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

    private WebApplicationFactory<Program> Start(string storagePath, string? webRoot = null, string? proxyAddress = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Storage:Directory"] = storagePath,
            ["Storage:ProtectionCertificatePath"] = Path.Combine(_root.FullName, "protection.pfx"),
            ["Storage:ProtectionCertificatePasswordFile"] = Path.Combine(_root.FullName, "password"),
            ["Entra:TenantId"] = "11111111-1111-1111-1111-111111111111",
            ["Entra:ClientId"] = "22222222-2222-2222-2222-222222222222",
            ["Entra:ClientSecretFile"] = Path.Combine(_root.FullName, "entra-secret"),
        };
        if (proxyAddress is not null)
        {
            settings["ReverseProxy:TrustedAddress"] = proxyAddress;
        }

        var app = new HomeEnergyFactory(settings).WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            if (webRoot is not null)
            {
                builder.UseWebRoot(webRoot);
            }
            builder.ConfigureServices(services =>
                services.Configure<OpenIdConnectOptions>(OpenIdConnectDefaults.AuthenticationScheme, options =>
                    options.Configuration = new OpenIdConnectConfiguration
                    {
                        AuthorizationEndpoint = "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/oauth2/v2.0/authorize",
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
            // Model a completed OIDC sign-in without contacting a tenant or bypassing the real cookie handler.
            var (name, value) = CreateSessionCookie(app, Guid.NewGuid(), isAdmin.Value);
            client.DefaultRequestHeaders.Add("Cookie", $"{name}={value}");
        }

        return client;
    }

    private static (string Name, string Value) CreateSessionCookie(WebApplicationFactory<Program> app, Guid subject, bool isAdmin)
    {
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
        var identity = new ClaimsIdentity([new Claim("sub", subject.ToString("D"))], "Cookies", "name", "roles");
        if (isAdmin)
        {
            identity.AddClaim(new Claim("roles", "HomeEnergy.Admin"));
        }

        var properties = new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10) };
        return (options.Cookie.Name!, options.TicketDataFormat.Protect(new AuthenticationTicket(new ClaimsPrincipal(identity), properties, "Cookies")));
    }

    private static async Task AddCsrfTokenAsync(HttpClient client)
    {
        using var response = await client.GetAsync("/api/auth/session");
        var session = await ReadJsonAsync(response);
        Assert.True(session.GetProperty("signInAvailable").GetBoolean(), "The HTTPS host must load its Entra configuration.");
        Assert.True(session.GetProperty("signedIn").GetBoolean());
        client.DefaultRequestHeaders.Add("X-CSRF-Token", session.GetProperty("csrfToken").GetString());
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
