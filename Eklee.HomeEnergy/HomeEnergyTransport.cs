namespace Eklee.HomeEnergy;

using Microsoft.AspNetCore.Connections.Features;

internal static class HomeEnergyTransport
{
    internal static bool AllowsAuthentication(HttpContext context, IConfiguration configuration) =>
        configuration.GetValue<bool>("ReverseProxy:PrivateHttpUpstream")
        || (context.Request.IsHttps && context.Features.Get<ITlsHandshakeFeature>() is not null);
}
