namespace Eklee.HomeEnergy;

using Microsoft.AspNetCore.Http.HttpResults;

/// <summary>Latest thermostat status and today's runtime for routine server-side polling.</summary>
internal sealed record EnergyDashboardResponse(DateTimeOffset GeneratedAt, EnergyThermostatsResponse Thermostats,
    EnergyRuntimeResponse Runtime);

/// <summary>Collection status, latest observations, and any collector warnings.</summary>
internal sealed record EnergyThermostatsResponse(DateTimeOffset GeneratedAt, bool Enabled, EnergyThermostatResponse[] Devices,
    string? Error, string? WeatherError);

/// <summary>A thermostat and its latest sample, if one has been saved.</summary>
internal sealed record EnergyThermostatResponse(long Id, string Name, EnergyObservationResponse? Latest);

/// <summary>A saved observation with indoor temperature in C or F, outdoor temperature in Celsius, and relative humidity percent.</summary>
internal sealed record EnergyObservationResponse(DateTimeOffset Observed, double Temperature, string Unit,
    double? Humidity, string? Mode, string? Activity, double? OutdoorCelsius, bool Stale);

/// <summary>Estimated runtime for the specified date in the home time zone.</summary>
internal sealed record EnergyRuntimeResponse(DateTimeOffset GeneratedAt, DateOnly Date, string TimeZone,
    EnergyRuntimeDeviceResponse[] Devices);

/// <summary>Estimated minutes by activity, with no total when the device has no covered interval.</summary>
internal sealed record EnergyRuntimeDeviceResponse(long Id, string Name, HvacRuntimeResponse? Total);

internal static class EnergyFeedEndpoints
{
    internal static void MapEnergyFeedEndpoints(this WebApplication app)
    {
        var feed = app.MapGroup("/api")
            .RequireAuthorization(HomeEnergyAuth.FeedPolicy)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status500InternalServerError);

        feed.MapGet("/dashboard", GetDashboardAsync)
            .WithName("GetEnergyDashboard")
            .WithSummary("Get thermostat status and today's runtime in one response.")
            .ProducesProblem(StatusCodes.Status409Conflict);
        feed.MapGet("/thermostats", GetThermostatsAsync)
            .WithName("GetEnergyThermostats")
            .WithSummary("Get the latest thermostat observations and their freshness.");
        feed.MapGet("/hvac/runtime", async (IHvacReports reports, TimeZoneInfo zone, TimeProvider clock, CancellationToken ct) =>
                TypedResults.Ok(await ReadRuntimeAsync(reports, zone, clock.GetUtcNow(), ct)))
            .WithName("GetEnergyRuntime")
            .WithSummary("Get today's estimated runtime minutes in the home time zone.");
    }

    private static async Task<Results<Ok<EnergyDashboardResponse>, ProblemHttpResult>> GetDashboardAsync(
        HomeEnergyStore store, ThermostatCollector collector, IHvacReports reports, TimeZoneInfo zone, TimeProvider clock,
        CancellationToken ct)
    {
        var (revision, history) = await ThermostatEndpoints.ReadHistoryAsync(store, collector, clock, ct, samplesPerDevice: 1);
        var generatedAt = clock.GetUtcNow();
        var runtime = await ReadRuntimeAsync(reports, zone, generatedAt, ct);
        if (!await store.IsThermostatRevisionCurrentAsync(revision, ct))
            return TypedResults.Problem("Thermostat settings changed while reading the dashboard. Retry the request.",
                statusCode: StatusCodes.Status409Conflict);
        return TypedResults.Ok(new EnergyDashboardResponse(generatedAt, ToThermostats(history, generatedAt), runtime));
    }

    private static async Task<Ok<EnergyThermostatsResponse>> GetThermostatsAsync(
        HomeEnergyStore store, ThermostatCollector collector, TimeProvider clock, CancellationToken ct)
    {
        var (_, history) = await ThermostatEndpoints.ReadHistoryAsync(store, collector, clock, ct, samplesPerDevice: 1);
        return TypedResults.Ok(ToThermostats(history, clock.GetUtcNow()));
    }

    private static EnergyThermostatsResponse ToThermostats(ThermostatHistoryResponse history, DateTimeOffset generatedAt) =>
        new(generatedAt, history.Enabled, history.Devices.Select(device => new EnergyThermostatResponse(device.Id, device.Name,
            device.Readings.FirstOrDefault() is { } sample
                ? new(sample.Observed, sample.Reading.Temperature, sample.Reading.Unit, sample.Reading.Humidity,
                    sample.Reading.Mode?.ToString(), sample.Reading.Activity?.ToString(), sample.OutdoorCelsius, sample.Stale)
                : null)).ToArray(), history.Error, history.WeatherError);

    private static async Task<EnergyRuntimeResponse> ReadRuntimeAsync(IHvacReports reports, TimeZoneInfo zone,
        DateTimeOffset generatedAt, CancellationToken ct)
    {
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(generatedAt, zone).DateTime);
        var report = await reports.ReadAsync(date, HvacPeriod.Daily, zone, ct);
        return new(generatedAt, report.Date, report.TimeZone,
            report.Devices.Select(device => new EnergyRuntimeDeviceResponse(device.Id, device.Name, device.Total)).ToArray());
    }
}
