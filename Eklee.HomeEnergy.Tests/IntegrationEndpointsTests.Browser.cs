namespace Eklee.HomeEnergy.Tests;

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
        var subject = Environment.GetEnvironmentVariable("HOME_ENERGY_E2E") switch
        {
            "local" => Guid.NewGuid(),
            "entra" => await ValidateWorkloadIdentityAsync(),
            _ => throw new InvalidOperationException("HOME_ENERGY_E2E must be local or entra."),
        };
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
        await context.RouteAsync("**/*", route =>
            new Uri(route.Request.Url).GetLeftPart(UriPartial.Authority) == origin
                ? route.ContinueAsync()
                : route.AbortAsync());
        var page = await context.NewPageAsync();
        await page.GotoAsync("/?settings=integrations");
        await Expect(page.GetByText("Administrator sign-in is required to view integrations.")).ToBeVisibleAsync();

        var (name, value) = CreateSessionCookie(app, subject, isAdmin: true);
        await context.AddCookiesAsync([new Cookie
        {
            Name = name,
            Value = value,
            Url = origin,
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteAttribute.Strict,
        }]);
        await page.GotoAsync("/");
        await Expect(page.GetByText("API connected", new() { Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Settings > Integrations" }).ClickAsync();
        await page.GetByLabel("Integration name").FillAsync("Chromium integration");
        await page.GetByRole(AriaRole.Button, new() { Name = "Generate key" }).ClickAsync();
        await Expect(page.GetByLabel("Full key")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Done" }).ClickAsync();

        await page.ReloadAsync();
        await Expect(page.GetByText("Chromium integration", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByLabel("Full key")).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Link, new() { Name = "Sign in with Microsoft" })).ToBeVisibleAsync();
    }

    private static async Task<Guid> ValidateWorkloadIdentityAsync()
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
        return principal;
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
