namespace Eklee.HomeEnergy;

using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

internal sealed class IntegrationKeyHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder,
    IHomeEnergyStore store, IConfiguration configuration)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    private string HeaderScheme => Scheme.Name == HomeEnergyAuth.LegacyKeyScheme ? "Bearer" : HomeEnergyAuth.KeyScheme;

    /// <inheritdoc/>
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!HomeEnergyTransport.AllowsAuthentication(Context, configuration)
            || !AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header)
            || !header.Scheme.Equals(HeaderScheme, StringComparison.OrdinalIgnoreCase)
            || header.Parameter is not { Length: HomeEnergyStore.KeyLength } key
            || !key.All(char.IsAsciiHexDigit)
            || !await store.IsActiveKeyAsync(key, Context.RequestAborted))
        {
            return AuthenticateResult.NoResult();
        }

        var identity = new ClaimsIdentity(Scheme.Name);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name));
    }

    /// <inheritdoc/>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = HeaderScheme;
        return base.HandleChallengeAsync(properties);
    }
}
