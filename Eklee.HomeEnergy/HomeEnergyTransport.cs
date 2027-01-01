namespace Eklee.HomeEnergy;

using System.Net;
using Microsoft.AspNetCore.Connections.Features;

internal static class HomeEnergyTransport
{
    private static readonly object TrustedProxyHttps = new();

    internal static void UseHomeEnergyProxy(this WebApplication app)
    {
        var configuredAddress = app.Configuration["ReverseProxy:TrustedAddress"];
        if (configuredAddress is null)
        {
            return;
        }

        if (!IPAddress.TryParse(configuredAddress, out var address)
            || Normalize(address).Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
        {
            throw new InvalidOperationException("ReverseProxy:TrustedAddress must be the IP address of a single trusted proxy.");
        }

        var trustedAddress = Normalize(address);
        app.Use(async (context, next) =>
        {
            // Trust only the socket peer and a single scheme value, never an address from a header.
            if (context.Connection.RemoteIpAddress is { } remote && trustedAddress.Equals(Normalize(remote))
                && context.Request.Headers["X-Forwarded-Proto"] is { Count: 1 } forwarded
                && string.Equals(forwarded[0], "https", StringComparison.OrdinalIgnoreCase))
            {
                context.Request.Scheme = "https";
                context.Items[TrustedProxyHttps] = true;
            }

            await next(context);
        });
    }

    internal static bool IsHttps(HttpContext context) =>
        context.Request.IsHttps && (context.Features.Get<ITlsHandshakeFeature>() is not null
            || context.Items.ContainsKey(TrustedProxyHttps));

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
