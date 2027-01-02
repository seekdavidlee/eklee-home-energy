namespace Eklee.HomeEnergy;

using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

/// <summary>Contains dashboard readings only when thermostat collection is enabled.</summary>
internal sealed record ThermostatHistoryResponse(bool Enabled, IReadOnlyList<ThermostatHistoryDeviceResponse> Devices,
    string? Error, string? WeatherError);

/// <summary>Contains a detected thermostat and up to three samples, newest first.</summary>
internal sealed record ThermostatHistoryDeviceResponse(long Id, string Name, IReadOnlyList<ThermostatSampleResponse> Readings);

/// <summary>Contains a saved indoor reading, its optional outdoor temperature in Celsius, and its freshness.</summary>
internal sealed record ThermostatSampleResponse(DateTimeOffset Observed, HvacReading Reading, double? OutdoorCelsius,
    bool Stale = false);

internal static class ThermostatEndpoints
{
    internal static void MapThermostatEndpoints(this WebApplication app)
    {
        var endpoints = app.MapGroup("/api/admin/thermostats").RequireAuthorization(HomeEnergyAuth.AdminPolicy);
        endpoints.MapGet("", GetAsync);
        endpoints.MapGet("/recent-readings", GetRecentReadingsAsync)
            .WithSummary("Get recent thermostat readings")
            .WithDescription("Returns up to three saved readings per active-account thermostat, newest first, with freshness and collector errors.");
        endpoints.MapGet("/runtime-report", GetRuntimeReportAsync)
            .WithName("GetHvacRuntimeReport")
            .WithSummary("Get estimated HVAC runtime and temperature history")
            .WithDescription("Returns hourly or daily buckets in the home time zone, for all current-account thermostats.");
        endpoints.MapPut("/account", SaveAccountAsync).WithMetadata(new RequestSizeLimitAttribute(8192));
        endpoints.MapPut("/collection", SaveCollectionAsync).WithMetadata(new RequestSizeLimitAttribute(8192));
        endpoints.MapGet("/weather-locations", FindWeatherLocationsAsync)
            .WithSummary("Look up weather locations by US ZIP code")
            .WithDescription("Returns matching cities and states without changing the saved weather location.")
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway);
        endpoints.MapPost("/test", TestAsync)
            .WithSummary("Test the saved Honeywell TCC account")
            .WithDescription("Discovers devices and starts collection if at least one is found.")
            .Produces<HvacDevice[]>()
            .Produces(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway);
    }

    private static async Task<Results<Ok<HvacReportResponse>, ValidationProblem>> GetRuntimeReportAsync(
        string? date, string? period, IHvacReports reports, TimeZoneInfo zone, TimeProvider clock, CancellationToken ct)
    {
        var selectedDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);
        if (date is not null && (!DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out selectedDate) || selectedDate.Year is < 2 or > 9998))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["date"] = ["Choose a valid date in yyyy-MM-dd format between years 2 and 9998."],
            });
        var selectedPeriod = period switch
        {
            null or "daily" => (HvacPeriod?)HvacPeriod.Daily,
            "weekly" => HvacPeriod.Weekly,
            "monthly" => HvacPeriod.Monthly,
            _ => null,
        };
        if (selectedPeriod is not { } view)
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["period"] = ["Choose daily, weekly, or monthly."],
            });
        return TypedResults.Ok(await reports.ReadAsync(selectedDate, view, zone, ct));
    }

    private static async Task<Ok<ThermostatHistoryResponse>> GetRecentReadingsAsync(HomeEnergyStore store,
        ThermostatCollector collector, TimeProvider clock, CancellationToken ct) =>
        TypedResults.Ok((await ReadHistoryAsync(store, collector, clock, ct)).History);

    internal static async Task<(long Revision, ThermostatHistoryResponse History)> ReadHistoryAsync(HomeEnergyStore store,
        ThermostatCollector collector, TimeProvider clock, CancellationToken ct, int samplesPerDevice = 3)
    {
        var (revision, enabled, devices) = await store.ReadThermostatHistoryAsync(ct, samplesPerDevice);
        var status = collector.Status;
        var current = enabled && status.Revision == revision;
        var now = clock.GetUtcNow();
        var readings = devices.Select(device => device with
        {
            Readings = device.Readings.Select(sample => sample with
            {
                Stale = IsStale(device.Id, sample.Observed, now, current, status),
            }).ToArray(),
        }).ToArray();
        return (revision, new ThermostatHistoryResponse(enabled, readings,
            CollectorError(enabled, current, status), current ? status.WeatherError : null));
    }

    private static async Task<IResult> GetAsync(HomeEnergyStore store, ThermostatCollector collector, TimeProvider clock,
        CancellationToken ct)
    {
        var settings = await store.ReadThermostatSettingsAsync(ct);
        var readings = await store.ReadLatestHvacAsync(ct);
        var status = collector.Status;
        var current = settings.Enabled && status.Revision == settings.Revision;
        var now = clock.GetUtcNow();
        return Results.Ok(new
        {
            configured = settings.Account is not null,
            settings.Enabled,
            settings.Latitude,
            settings.Longitude,
            error = CollectorError(settings.Enabled, current, status),
            weatherError = current ? status.WeatherError : null,
            devices = readings.Select(device => new
            {
                device.Id, device.Name, device.Observed, device.Reading, device.OutdoorCelsius,
                stale = device.Observed is { } time && IsStale(device.Id, time, now, current, status),
            }),
        });
    }

    private static string? CollectorError(bool enabled, bool current, ThermostatPollStatus status) =>
        current || (enabled && status.Revision is null) ? status.Error : null;

    private static bool IsStale(long deviceId, DateTimeOffset observed, DateTimeOffset now, bool current,
        ThermostatPollStatus status) =>
        !current || !status.FreshDevices.Contains(deviceId) || now - observed > ThermostatCollector.Freshness || observed > now;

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

    private static async Task<IResult> SaveCollectionAsync(CollectionRequest request, HomeEnergyStore store, CancellationToken ct)
    {
        if (request.Enabled is true)
            return Results.Conflict(new { message = "Test the saved TCC account to start collection." });
        if ((request.Latitude.HasValue != request.Longitude.HasValue) ||
            request.Latitude is < -90 or > 90 || request.Longitude is < -180 or > 180)
            return Invalid("coordinates", "Enter both valid coordinates or leave both blank.");
        var settings = await store.ReadThermostatSettingsAsync(ct);
        return await WriteAsync(store, request.Enabled is false ? settings with { Enabled = false } : settings with
        {
            Latitude = request.Latitude, Longitude = request.Longitude,
        }, ct);
    }

    private static async Task<Results<Ok<WeatherLocationResponse[]>, ValidationProblem, ProblemHttpResult>>
        FindWeatherLocationsAsync(string? zip, IWeatherZipLookup lookup, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        if (zip is not { Length: 5 } || !zip.All(char.IsAsciiDigit))
            return TypedResults.ValidationProblem(new Dictionary<string, string[]>
            {
                ["zip"] = ["Enter a five-digit US ZIP code."],
            });
        try
        {
            var locations = await lookup.FindAsync(zip, ct);
            return locations.Length > 0 ? TypedResults.Ok(locations)
                : TypedResults.Problem("No US location was found for this ZIP code.", statusCode: 404);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
            ex is HttpRequestException or IOException or InvalidDataException or JsonException or OperationCanceledException)
        {
            loggerFactory.CreateLogger(nameof(ThermostatEndpoints))
                .LogWarning("Open-Meteo ZIP lookup failed ({ErrorType}).", ex.GetType().Name);
            return TypedResults.Problem("Weather location lookup is unavailable. Try again.", statusCode: 502);
        }
    }

    private static async Task<IResult> TestAsync(HomeEnergyStore store, ThermostatAccount account, Func<TccClient> createClient,
        ThermostatCollector collector, TimeProvider clock, ILoggerFactory loggerFactory, CancellationToken ct)
    {
        var settings = await store.ReadThermostatSettingsAsync(ct);
        if (settings.Account is null || settings.Enabled)
            return Results.Conflict(new { message = "Save a TCC account and keep collection disabled before testing." });
        using var client = createClient();
        HvacDevice[] devices;
        try
        {
            devices = await client.DiscoverAsync(account.Read(settings.Account), clock.GetLocalNow(), ct);
        }
        catch (Exception ex) when (TccClient.IsProviderFailure(ex) && !ct.IsCancellationRequested)
        {
            loggerFactory.CreateLogger(nameof(ThermostatEndpoints)).LogWarning("Honeywell TCC connection test failed.");
            return Results.Problem("Could not discover devices. Check the TCC credentials and provider connectivity.", statusCode: 502);
        }
        if (devices.Length > 0)
        {
            if (!await store.WriteThermostatSettingsAsync(settings with { Enabled = true }, ct))
                return SettingsChanged();
            collector.RequestPoll(settings.Revision + 1);
        }
        return Results.Ok(devices);
    }

    private static async Task<IResult> WriteAsync(HomeEnergyStore store, ThermostatSettings settings, CancellationToken ct) =>
        await store.WriteThermostatSettingsAsync(settings, ct) ? Results.NoContent() : SettingsChanged();

    private static IResult SettingsChanged() =>
        Results.Conflict(new { message = "Thermostat settings changed. Refresh and retry." });

    private static IResult Invalid(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    private sealed record AccountRequest(string? Username, string? Password);
    /// <summary>Stops collection or updates the optional weather coordinates.</summary>
    private sealed record CollectionRequest(bool? Enabled, double? Latitude, double? Longitude);
}
