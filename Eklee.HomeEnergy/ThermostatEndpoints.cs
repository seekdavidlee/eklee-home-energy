namespace Eklee.HomeEnergy;

using Microsoft.AspNetCore.Mvc;

internal static class ThermostatEndpoints
{
    internal static void MapThermostatEndpoints(this WebApplication app)
    {
        var endpoints = app.MapGroup("/api/admin/thermostats").RequireAuthorization(HomeEnergyAuth.AdminPolicy);
        endpoints.MapGet("", GetAsync);
        endpoints.MapPut("/account", SaveAccountAsync).WithMetadata(new RequestSizeLimitAttribute(8192));
        endpoints.MapPut("/collection", SaveCollectionAsync).WithMetadata(new RequestSizeLimitAttribute(8192));
        endpoints.MapPost("/test", TestAsync);
    }

    private static async Task<IResult> GetAsync(HomeEnergyStore store, ThermostatCollector collector, TimeProvider clock,
        CancellationToken ct)
    {
        var settings = await store.ReadThermostatSettingsAsync(ct);
        var readings = await store.ReadLatestHvacAsync(ct);
        var status = collector.Status;
        var running = collector.Allowed && settings.Enabled;
        var current = running && status.Revision == settings.Revision;
        var now = clock.GetUtcNow();
        return Results.Ok(new
        {
            configured = settings.Account is not null,
            settings.Enabled,
            allowed = collector.Allowed,
            settings.Latitude,
            settings.Longitude,
            error = current || (running && status.Revision is null) ? status.Error : null,
            weatherError = current ? status.WeatherError : null,
            devices = readings.Select(device => new
            {
                device.Id, device.Name, device.Observed, device.Reading, device.OutdoorCelsius,
                stale = device.Observed is { } time && (!current || !status.FreshDevices.Contains(device.Id) ||
                    now - time > ThermostatCollector.Freshness || time > now),
            }),
        });
    }

    private static async Task<IResult> SaveAccountAsync(AccountRequest request, HomeEnergyStore store,
        ThermostatAccount account, CancellationToken ct)
    {
        var username = request.Username?.Trim();
        if (string.IsNullOrEmpty(username) || username.Length > 320 || string.IsNullOrWhiteSpace(request.Password) ||
            request.Password.Length > 1024)
            return Invalid("account", "Enter a Honeywell TCC username and password.");
        var settings = await store.ReadThermostatSettingsAsync(ct);
        if (settings.Enabled)
            return Results.Conflict(new { message = "Disable collection before replacing the account." });
        return await WriteAsync(store, settings with { Account = account.Protect(username, request.Password) }, ct);
    }

    private static async Task<IResult> SaveCollectionAsync(CollectionRequest request, HomeEnergyStore store,
        ThermostatCollector collector, CancellationToken ct)
    {
        if (request.Enabled is not bool enabled)
            return Invalid("enabled", "Choose whether collection is enabled.");
        if ((request.Latitude.HasValue != request.Longitude.HasValue) ||
            request.Latitude is < -90 or > 90 || request.Longitude is < -180 or > 180)
            return Invalid("coordinates", "Enter both valid coordinates or leave both blank.");
        var settings = await store.ReadThermostatSettingsAsync(ct);
        if (enabled && (!collector.Allowed || settings.Account is null))
            return Results.Conflict(new { message = "Enabling collection requires a saved TCC account and operator approval." });
        return await WriteAsync(store, settings with
        {
            Enabled = enabled, Latitude = request.Latitude, Longitude = request.Longitude,
        }, ct);
    }

    private static async Task<IResult> TestAsync(HomeEnergyStore store, ThermostatAccount account, Func<TccClient> createClient,
        TimeProvider clock, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        var settings = await store.ReadThermostatSettingsAsync(ct);
        if (settings.Account is null || settings.Enabled)
            return Results.Conflict(new { message = "Save a TCC account and keep collection disabled before testing." });
        using var client = createClient();
        try
        {
            return Results.Ok(await client.DiscoverAsync(account.Read(settings.Account), clock.GetLocalNow(), ct));
        }
        catch (Exception ex) when (TccClient.IsProviderFailure(ex) && !ct.IsCancellationRequested)
        {
            loggerFactory.CreateLogger(nameof(ThermostatEndpoints)).LogWarning("Honeywell TCC connection test failed.");
            return Results.Problem("Could not discover devices. Check the TCC credentials and provider connectivity.", statusCode: 502);
        }
    }

    private static async Task<IResult> WriteAsync(HomeEnergyStore store, ThermostatSettings settings, CancellationToken ct) =>
        await store.WriteThermostatSettingsAsync(settings, ct) ? Results.NoContent() :
            Results.Conflict(new { message = "Thermostat settings changed. Refresh and retry." });

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private sealed record AccountRequest(string? Username, string? Password);
    private sealed record CollectionRequest(bool? Enabled, double? Latitude, double? Longitude);
}
