namespace Eklee.HomeEnergy.Tests;

using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

public sealed partial class IntegrationEndpointsTests
{
    /// <summary>Exercises the signed-in UI against the real HTTPS endpoints and isolated storage.</summary>
    [BrowserFact]
    public async Task GivenAdminSession_WhenKeyIsCreatedInChromium_OnlyMetadataSurvivesReload()
    {
        switch (Environment.GetEnvironmentVariable("HOME_ENERGY_E2E"))
        {
            case "local":
                break;
            case "entra":
                await ValidateWorkloadIdentityAsync();
                break;
            default:
                throw new InvalidOperationException("HOME_ENERGY_E2E must be local or entra.");
        }
        var subject = Guid.Parse(AdminObjectId);
        var webRoot = RequireEnvironment("E2E_WEB_ROOT");
        Assert.True(File.Exists(Path.Combine(webRoot, "index.html")), "Build the UI before running the Chromium test.");
        await using var app = Start(Path.Combine(_root.FullName, "browser-data"), Path.GetFullPath(webRoot));
        using var client = CreateClient(app);
        var origin = client.BaseAddress!.GetLeftPart(UriPartial.Authority);

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync();
        await using var context = await browser.NewContextAsync(new()
        {
            BaseURL = origin,
            IgnoreHTTPSErrors = true,
        });
        string? nonce = null;
        var authorize = $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/authorize";
        var token = $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token";
        var cors = new Dictionary<string, string>
        {
            ["Access-Control-Allow-Origin"] = origin,
            ["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS",
            ["Access-Control-Allow-Headers"] = "*",
        };
        await context.RouteAsync("**/*", async route =>
        {
            var url = new Uri(route.Request.Url);
            if (url.GetLeftPart(UriPartial.Authority) == origin)
            {
                await route.ContinueAsync();
            }
            else if (url.Host == "login.microsoftonline.com" && route.Request.Method == "OPTIONS")
            {
                await route.FulfillAsync(new() { Status = 204, Headers = cors });
            }
            else if (url.AbsolutePath == $"/{Tenant}/v2.0/.well-known/openid-configuration"
                && url.Host == "login.microsoftonline.com")
            {
                await route.FulfillAsync(new() { Headers = cors, Json = new
                {
                    issuer = Issuer,
                    authorization_endpoint = authorize,
                    token_endpoint = token,
                    end_session_endpoint = $"{Issuer}/logout",
                } });
            }
            else if (url.GetLeftPart(UriPartial.Path) == authorize)
            {
                var query = QueryHelpers.ParseQuery(url.Query);
                nonce = query["nonce"].ToString();
                Assert.NotEmpty(nonce);
                Assert.Equal("S256", query["code_challenge_method"].ToString());
                Assert.Contains($"api://{Audience}/access_as_user", query["scope"].ToString());
                Assert.Equal($"{origin}/", query["redirect_uri"].ToString());
                await route.FulfillAsync(new() { Status = 302, Headers = new Dictionary<string, string>
                {
                    ["Location"] = $"{origin}/#code=test-auth-code&state={Uri.EscapeDataString(query["state"].ToString())}",
                } });
            }
            else if (url.GetLeftPart(UriPartial.Path) == token && nonce is not null)
            {
                Assert.Contains("code=test-auth-code", route.Request.PostData);
                Assert.Contains("code_verifier=", route.Request.PostData);
                await route.FulfillAsync(new() { Headers = cors, Json = new
                {
                    token_type = "Bearer",
                    scope = $"api://{Audience}/access_as_user",
                    expires_in = 600,
                    ext_expires_in = 600,
                    access_token = CreateTestToken(subject),
                    id_token = CreateTestToken(subject, nonce: nonce),
                    client_info = Base64UrlEncoder.Encode(JsonSerializer.Serialize(new { uid = subject, utid = Tenant })),
                } });
            }
            else
            {
                await route.AbortAsync();
            }
        });
        var page = await context.NewPageAsync();
        await page.GotoAsync("/?settings=integrations");
        await Expect(page.GetByText("Administrator sign-in is required to view integrations.")).ToBeVisibleAsync();
        await Expect(page).ToHaveURLAsync($"{origin}/settings/integrations");
        await Expect(page.GetByRole(AriaRole.Navigation, new() { Name = "Main navigation" })).ToHaveCountAsync(0);

        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in with Microsoft" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign out" })).ToBeVisibleAsync();
        var navigation = page.GetByRole(AriaRole.Navigation, new() { Name = "Main navigation" });
        await navigation.GetByRole(AriaRole.Link, new() { Name = "Dashboard" }).ClickAsync();
        await Expect(page.GetByText("No thermostat configured.", new() { Exact = true })).ToBeVisibleAsync();
        var runtimeReports = navigation.GetByRole(AriaRole.Link, new() { Name = "HVAC runtime reports" });
        await runtimeReports.ClickAsync();
        await Expect(page).ToHaveURLAsync($"{origin}/hvac-runtime-reports");
        await page.ReloadAsync();
        await Expect(runtimeReports).ToHaveAttributeAsync("aria-current", "page");
        await Expect(page.GetByText("No thermostat history is available for the current account.")).ToBeVisibleAsync();
        await navigation.GetByRole(AriaRole.Link, new() { Name = "Settings" }).ClickAsync();
        await Expect(page).ToHaveURLAsync($"{origin}/settings/integrations");
        await Expect(navigation.GetByRole(AriaRole.Link, new() { Name = "Settings" })).ToHaveAttributeAsync("aria-current", "page");
        var sections = page.GetByRole(AriaRole.Navigation, new() { Name = "Settings sections" });
        await Expect(sections.GetByRole(AriaRole.Link, new() { Name = "Integrations" })).ToHaveAttributeAsync("aria-current", "page");
        await page.GetByLabel("Integration name").FillAsync("Chromium integration");
        await page.GetByRole(AriaRole.Button, new() { Name = "Generate key" }).ClickAsync();
        await Expect(page.GetByLabel("Full key")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();

        await page.SetViewportSizeAsync(320, 720);
        await page.ReloadAsync();
        await Expect(page.GetByText("Chromium integration", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByLabel("Full key")).ToHaveCountAsync(0);
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"),
            "The Settings page should fit a phone viewport without page-level horizontal scrolling.");
        await page.GotoAsync("/settings");
        await Expect(page).ToHaveURLAsync($"{origin}/settings/integrations");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Sign in with Microsoft" })).ToBeVisibleAsync();
        await Expect(navigation).ToHaveCountAsync(0);
    }

    private static async Task ValidateWorkloadIdentityAsync()
    {
        var tenant = Guid.Parse(RequireEnvironment("E2E_TENANT_ID"));
        var audience = Guid.Parse(RequireEnvironment("E2E_API_CLIENT_ID"));
        var client = Guid.Parse(RequireEnvironment("E2E_CLIENT_ID"));
        var principal = Guid.Parse(RequireEnvironment("E2E_PRINCIPAL_OBJECT_ID"));
        var token = RequireEnvironment("E2E_ACCESS_TOKEN");
        Environment.SetEnvironmentVariable("E2E_ACCESS_TOKEN", null);
        var issuer = $"https://login.microsoftonline.com/{tenant:D}/v2.0";
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(
            token,
            new TokenValidationParameters
            {
                ConfigurationManager = new ConfigurationManager<OpenIdConnectConfiguration>(
                    $"{issuer}/.well-known/openid-configuration", new OpenIdConnectConfigurationRetriever()),
                ValidIssuer = issuer,
                ValidAudience = audience.ToString("D"),
                ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                ValidateIssuerSigningKey = true,
            });

        Assert.True(result.IsValid, "Entra did not issue a valid token for the configured test API.");
        var identity = Assert.IsAssignableFrom<System.Security.Claims.ClaimsIdentity>(result.ClaimsIdentity);
        Assert.Equal(tenant, Guid.Parse(identity.FindFirst("tid")?.Value ?? string.Empty));
        Assert.Equal(client, Guid.Parse(identity.FindFirst("azp")?.Value ?? string.Empty));
        Assert.Equal(principal, Guid.Parse(identity.FindFirst("oid")?.Value ?? string.Empty));
        Assert.False(identity.HasClaim(claim => claim.Type == "scp"), "The test requires an app-only token.");
        Assert.True(identity.HasClaim("roles", "HomeEnergy.Ci"), "The workload does not have the HomeEnergy.Ci app role.");
    }

    private static string RequireEnvironment(string name) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"{name} is required for the Chromium test.");

    private sealed class BrowserFactAttribute : FactAttribute
    {
        public BrowserFactAttribute()
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("HOME_ENERGY_E2E")))
            {
                Skip = "Set HOME_ENERGY_E2E to run Chromium.";
            }
        }
    }
}
