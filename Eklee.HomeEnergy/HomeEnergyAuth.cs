namespace Eklee.HomeEnergy;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

internal static class HomeEnergyAuth
{
    internal const string AdminPolicy = "HomeEnergyAdmin";
    internal const string KeyPolicy = "IntegrationRead";
    internal const string FeedPolicy = "IntegrationFeedRead";
    internal const string KeyScheme = "IntegrationKey";
    internal const string LegacyKeyScheme = "LegacyIntegrationKey";
    internal const string DelegatedScope = "access_as_user";

    internal static BrowserAuthConfig? AddHomeEnergyAuth(this IServiceCollection services, IConfiguration configuration)
    {
        var tenant = configuration["Entra:TenantId"];
        var client = configuration["Entra:ClientId"];
        var api = configuration["Entra:ApiClientId"];
        var admin = configuration["Entra:AllowedUserObjectId"];
        BrowserAuthConfig? browser = null;
        Guid? allowedUser = null;
        if (tenant is not null || client is not null || api is not null || admin is not null)
        {
            if (!Guid.TryParse(tenant, out var tenantId) || tenantId == Guid.Empty
                || !Guid.TryParse(client, out var clientId) || clientId == Guid.Empty
                || !Guid.TryParse(api, out var apiId) || apiId == Guid.Empty || apiId == clientId
                || !Guid.TryParse(admin, out var adminId) || adminId == Guid.Empty)
            {
                throw new InvalidOperationException(
                    "Entra sign-in requires a tenant ID, distinct SPA and API application IDs, and an allowed user object ID.");
            }

            browser = new(tenantId, clientId, apiId, $"api://{apiId:D}/{DelegatedScope}");
            allowedUser = adminId;
        }

        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, IntegrationKeyHandler>(KeyScheme, _ => { })
            .AddScheme<AuthenticationSchemeOptions, IntegrationKeyHandler>(LegacyKeyScheme, _ => { })
            .AddJwtBearer(options =>
            {
                options.Events.OnMessageReceived = context =>
                {
                    if (browser is null || !HomeEnergyTransport.AllowsAuthentication(context.HttpContext, configuration))
                    {
                        context.NoResult();
                    }

                    return Task.CompletedTask;
                };
                if (browser is null)
                {
                    return;
                }

                options.Authority = $"https://login.microsoftonline.com/{browser.TenantId:D}/v2.0";
                options.Audience = browser.ApiClientId.ToString("D");
                options.MapInboundClaims = false;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidIssuer = options.Authority,
                    ValidAudience = options.Audience,
                    IgnoreTrailingSlashWhenValidatingAudience = false,
                    ValidateIssuerSigningKey = true,
                    ValidAlgorithms = [SecurityAlgorithms.RsaSha256],
                };
                options.Events.OnTokenValidated = context =>
                {
                    if (!Guid.TryParse(context.Principal?.FindFirst("tid")?.Value, out var tokenTenant)
                        || tokenTenant != browser.TenantId
                        || !Guid.TryParse(context.Principal?.FindFirst("azp")?.Value, out var tokenClient)
                        || tokenClient != browser.ClientId
                        || context.Principal?.FindFirst("scp")?.Value.Split(' ').Contains(DelegatedScope, StringComparer.Ordinal) != true)
                    {
                        context.Fail("The access token is not delegated to the configured Home Energy SPA.");
                    }

                    return Task.CompletedTask;
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, policy => policy.AddAuthenticationSchemes(JwtBearerDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => Guid.TryParse(context.User.FindFirst("oid")?.Value, out var user)
                    && user == allowedUser))
            .AddPolicy(KeyPolicy, policy => policy.AddAuthenticationSchemes(LegacyKeyScheme).RequireAuthenticatedUser())
            .AddPolicy(FeedPolicy, policy => policy.AddAuthenticationSchemes(KeyScheme).RequireAuthenticatedUser());
        return browser;
    }

    internal static void MapHomeEnergyAuth(this WebApplication app, BrowserAuthConfig? browser)
    {
        var auth = app.MapGroup("/api/auth");
        auth.MapGet("/config", (HttpContext context) =>
            browser is not null && HomeEnergyTransport.AllowsAuthentication(context, app.Configuration)
                ? Results.Ok(browser)
                : Results.NoContent())
            .WithSummary("Get the public SPA configuration when sign-in is enabled.");
        auth.MapGet("/session", () => TypedResults.NoContent())
            .RequireAuthorization(AdminPolicy)
            .WithSummary("Verify that the current delegated access token grants administrator access.");
    }
}

/// <summary>Public deployment settings used to request a delegated API token.</summary>
internal sealed record BrowserAuthConfig(Guid TenantId, Guid ClientId, Guid ApiClientId, string Scope);
