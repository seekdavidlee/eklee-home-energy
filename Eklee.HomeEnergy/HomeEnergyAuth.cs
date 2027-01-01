namespace Eklee.HomeEnergy;

using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

internal static class HomeEnergyAuth
{
    internal const string AdminRole = "HomeEnergy.Admin";
    internal const string AdminPolicy = "HomeEnergyAdmin";
    internal const string KeyPolicy = "IntegrationRead";
    internal const string KeyScheme = "IntegrationKey";
    internal const string SessionScheme = CookieAuthenticationDefaults.AuthenticationScheme;

    internal static X509Certificate2? LoadProtectionCertificate(IConfiguration configuration)
    {
        var path = configuration["Storage:ProtectionCertificatePath"];
        var passwordFile = configuration["Storage:ProtectionCertificatePasswordFile"];
        if (path is null && passwordFile is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(passwordFile))
        {
            throw new InvalidOperationException("Set both storage protection certificate settings.");
        }

        var certificate = X509CertificateLoader.LoadPkcs12FromFile(
            path, File.ReadAllText(passwordFile).TrimEnd('\r', '\n'), X509KeyStorageFlags.EphemeralKeySet);
        using var privateKey = certificate.GetRSAPrivateKey();
        if (privateKey is null)
        {
            certificate.Dispose();
            throw new InvalidOperationException("The storage protection certificate must include its RSA private key.");
        }

        return certificate;
    }

    internal static bool AddHomeEnergyAuth(this IServiceCollection services, IConfiguration configuration, bool hasProtection)
    {
        var tenant = configuration["Entra:TenantId"];
        var client = configuration["Entra:ClientId"];
        var secretPath = configuration["Entra:ClientSecretFile"];
        var enabled = tenant is not null || client is not null || secretPath is not null;
        var authentication = services.AddAuthentication(SessionScheme)
            .AddCookie(options =>
            {
                options.Cookie.Name = "__Host-HomeEnergy";
                options.Cookie.Path = "/";
                options.Cookie.HttpOnly = true;
                options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                options.Cookie.SameSite = SameSiteMode.Strict;
                options.ExpireTimeSpan = TimeSpan.FromHours(1);
                options.SlidingExpiration = false;
                options.Events.OnRedirectToLogin = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
                options.Events.OnRedirectToAccessDenied = context =>
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                };
                options.Events.OnValidatePrincipal = context =>
                {
                    if (!enabled || !IsDirectHttps(context.HttpContext))
                    {
                        context.RejectPrincipal();
                    }

                    return Task.CompletedTask;
                };
            })
            .AddScheme<AuthenticationSchemeOptions, IntegrationKeyHandler>(KeyScheme, _ => { });

        if (enabled)
        {
            if (!hasProtection || !Guid.TryParse(tenant, out var tenantId) || !Guid.TryParse(client, out var clientId)
                || string.IsNullOrWhiteSpace(secretPath))
            {
                throw new InvalidOperationException("Entra sign-in requires tenant and client IDs, a client secret file, and a storage protection certificate.");
            }

            var clientSecret = File.ReadAllText(secretPath).TrimEnd('\r', '\n');
            if (string.IsNullOrWhiteSpace(clientSecret))
            {
                throw new InvalidOperationException("The Entra client secret file is empty.");
            }

            authentication.AddOpenIdConnect(OpenIdConnectDefaults.AuthenticationScheme, options =>
            {
                options.Authority = $"https://login.microsoftonline.com/{tenantId:D}/v2.0";
                options.ClientId = clientId.ToString("D");
                options.ClientSecret = clientSecret;
                options.ResponseType = OpenIdConnectResponseType.Code;
                options.UsePkce = true;
                options.MapInboundClaims = false;
                options.SaveTokens = false;
                options.TokenValidationParameters.RoleClaimType = "roles";
                options.Events.OnMessageReceived = context =>
                {
                    if (!IsDirectHttps(context.HttpContext))
                    {
                        context.Fail("The sign-in callback requires direct HTTPS.");
                    }

                    return Task.CompletedTask;
                };
                options.Events.OnTokenValidated = context =>
                {
                    if (!Guid.TryParse(context.Principal?.FindFirst("tid")?.Value, out var tokenTenant) || tokenTenant != tenantId)
                    {
                        context.Fail("The sign-in token does not belong to the configured tenant.");
                    }

                    return Task.CompletedTask;
                };
                options.Events.OnRemoteFailure = context =>
                {
                    context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                        .CreateLogger("HomeEnergy.SignIn").LogWarning("Entra sign-in failed.");
                    context.HandleResponse();
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                };
            });
        }

        services.AddAuthorizationBuilder()
            .AddPolicy(AdminPolicy, policy => policy.AddAuthenticationSchemes(SessionScheme)
                .RequireAuthenticatedUser().RequireRole(AdminRole))
            .AddPolicy(KeyPolicy, policy => policy.AddAuthenticationSchemes(KeyScheme).RequireAuthenticatedUser());
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-Token";
            options.SuppressReadingTokenFromFormBody = true;
            options.Cookie.Name = "__Host-HomeEnergyCsrf";
            options.Cookie.Path = "/";
            options.Cookie.HttpOnly = true;
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
        });

        return enabled;
    }

    internal static void MapHomeEnergyAuth(this WebApplication app, bool enabled)
    {
        var auth = app.MapGroup("/api/auth");
        auth.MapGet("/session", (HttpContext context, IAntiforgery antiforgery) =>
        {
            var signedIn = context.User.Identity?.IsAuthenticated == true;
            return TypedResults.Ok(new SessionResponse(enabled && IsDirectHttps(context), signedIn,
                signedIn && context.User.IsInRole(AdminRole),
                signedIn ? antiforgery.GetAndStoreTokens(context).RequestToken : null));
        }).WithSummary("Get the current browser session and its request token.");

        auth.MapGet("/login", (HttpContext context) => enabled && IsDirectHttps(context)
            ? Results.Challenge(new AuthenticationProperties { RedirectUri = "/" }, [OpenIdConnectDefaults.AuthenticationScheme])
            : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "Entra sign-in is unavailable on this connection."))
            .WithSummary("Start Microsoft Entra sign-in over direct HTTPS.");

        auth.MapPost("/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(SessionScheme);
            return TypedResults.NoContent();
        }).RequireAuthorization().AddEndpointFilter(ValidateAntiforgeryAsync)
            .WithSummary("End the local browser session.");
    }

    internal static bool IsDirectHttps(HttpContext context) =>
        context.Request.IsHttps && context.Features.Get<ITlsHandshakeFeature>() is not null;

    internal static async ValueTask<object?> ValidateAntiforgeryAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var antiforgery = context.HttpContext.RequestServices.GetRequiredService<IAntiforgery>();
        try
        {
            await antiforgery.ValidateRequestAsync(context.HttpContext);
        }
        catch (AntiforgeryValidationException)
        {
            return TypedResults.Problem(statusCode: StatusCodes.Status400BadRequest, title: "The request token is missing or invalid.");
        }

        return await next(context);
    }
}

/// <summary>Describes the browser session without exposing identity tokens.</summary>
internal sealed record SessionResponse(bool SignInAvailable, bool SignedIn, bool IsAdmin, string? CsrfToken);
