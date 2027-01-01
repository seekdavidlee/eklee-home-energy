namespace Eklee.HomeEnergy;

using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;

internal sealed class ThermostatAccount(IDataProtectionProvider provider)
{
    private readonly IDataProtector _protector = provider.CreateProtector("HomeEnergy.Thermostats.Account.v1");

    internal string Protect(string username, string password) =>
        _protector.Protect(JsonSerializer.Serialize(new Account(username, password)));

    internal NetworkCredential Read(string protectedAccount)
    {
        var account = JsonSerializer.Deserialize<Account>(_protector.Unprotect(protectedAccount)) ?? throw new JsonException();
        return new(account.Username, account.Password);
    }

    private sealed record Account(string Username, string Password);
}

internal sealed class ThermostatCollector(HomeEnergyStore store, ThermostatAccount account, Func<TccClient> createClient,
    IHttpClientFactory clients, IConfiguration configuration, TimeProvider clock, ILogger<ThermostatCollector> logger)
    : BackgroundService
{
    internal const string WeatherClient = "ThermostatWeather";
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    internal static readonly TimeSpan Freshness = Interval + TimeSpan.FromSeconds(30);
    internal const string StorageError = "Thermostat storage is unavailable. Check the service logs and persistent volume.";
    internal const string ProviderError = "Could not read all thermostats from Honeywell TCC. Check the account and provider connectivity.";
    private readonly Channel<long> _pollRequests = Channel.CreateBounded<long>(new BoundedChannelOptions(1)
    {
        FullMode = BoundedChannelFullMode.DropOldest,
        SingleReader = true,
    });
    private TccClient? _client;
    private string? _sessionAccount;
    private long? _previousRevision;
    private Dictionary<long, PreviousHvacReading> _previous = [];
    private volatile ThermostatPollStatus _status = new(null, [], null, null);

    internal bool Allowed => configuration.GetValue<bool>("Thermostats:AllowCollection");
    internal ThermostatPollStatus Status => _status;

    internal void RequestPoll(long revision) => _pollRequests.Writer.TryWrite(revision);

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var started = clock.GetTimestamp();
                await PollAsync(stoppingToken);
                var remaining = Interval - clock.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                    continue;
                using var timer = new CancellationTokenSource(remaining, clock);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, timer.Token);
                try
                {
                    long requestedRevision;
                    do
                    {
                        requestedRevision = await _pollRequests.Reader.ReadAsync(wait.Token);
                    } while (requestedRevision <= Status.Revision);
                }
                catch (OperationCanceledException) when (timer.IsCancellationRequested && !stoppingToken.IsCancellationRequested)
                {
                    // The next scheduled poll is due.
                }
            }
        }
        finally
        {
            _client?.Dispose();
            _client = null;
        }
    }

    internal async Task PollAsync(CancellationToken ct)
    {
        long? revision = null;
        try
        {
            var settings = await store.ReadThermostatSettingsAsync(ct);
            revision = settings.Revision;
            if (!Allowed || !settings.Enabled || settings.Account is null)
            {
                _previous.Clear();
                _client?.Dispose();
                _client = null;
                _status = new(revision, [], null, null);
                return;
            }

            if (_previousRevision != revision)
                _previous.Clear();
            _previousRevision = revision;
            if (_client is null || _sessionAccount != settings.Account)
            {
                _client?.Dispose();
                _client = createClient();
                _sessionAccount = settings.Account;
            }

            using var providerDeadline = new CancellationTokenSource(TimeSpan.FromMinutes(1), clock);
            using var providerToken = CancellationTokenSource.CreateLinkedTokenSource(ct, providerDeadline.Token);
            var samples = new List<HvacSample>();
            string? error = null;
            try
            {
                var devices = await _client.DiscoverAsync(account.Read(settings.Account), clock.GetLocalNow(), providerToken.Token);
                foreach (var device in devices)
                {
                    if (providerDeadline.IsCancellationRequested)
                        break;
                    HvacReading? reading = null;
                    var stopReading = false;
                    try
                    {
                        reading = await _client.ReadDeviceAsync(device.Id, providerToken.Token);
                    }
                    catch (Exception ex) when (TccClient.IsProviderFailure(ex) && !ct.IsCancellationRequested)
                    {
                        stopReading = ex is HttpRequestException
                            { StatusCode: HttpStatusCode.TooManyRequests or HttpStatusCode.Unauthorized };
                    }
                    samples.Add(new(device, reading));
                    if (stopReading)
                        break;
                }
                if (devices.Length == 0)
                    error = "No thermostats were found in Honeywell TCC.";
                else if (samples.Count != devices.Length || samples.Any(sample => sample.Reading is null))
                    error = ProviderError;
            }
            catch (Exception ex) when (TccClient.IsProviderFailure(ex) && !ct.IsCancellationRequested)
            {
                error = ProviderError;
            }
            if (error is not null)
                logger.LogWarning("{ThermostatProviderError}", error);

            var observed = clock.GetUtcNow();
            double? outdoor = null;
            string? weatherError = null;
            if (samples.Any(sample => sample.Reading is not null) &&
                settings is { Latitude: double latitude, Longitude: double longitude })
            {
                try
                {
                    outdoor = await ReadOutdoorAsync(latitude, longitude, ct);
                }
                catch (Exception ex) when ((TccClient.IsProviderFailure(ex) || ex is InvalidDataException) && !ct.IsCancellationRequested)
                {
                    weatherError = "Open-Meteo outdoor temperature is unavailable. Indoor collection can continue.";
                    logger.LogWarning("{ThermostatWeatherError}", weatherError);
                }
            }

            var saved = samples.Count > 0 && await store.SaveHvacPollAsync(settings.Revision, observed, samples, outdoor, _previous, ct);
            _previous = saved ? samples.Where(sample => sample.Reading is not null).ToDictionary(
                sample => sample.Device.Id, sample => new PreviousHvacReading(observed, sample.Reading?.Activity)) : [];
            _status = new(revision, _previous.Keys.ToHashSet(), error, weatherError);
        }
        catch (Exception ex) when (ex is SqliteException or CryptographicException or InvalidDataException)
        {
            logger.LogWarning("Thermostat collection could not access protected settings or HVAC storage ({ErrorType}).",
                ex.GetType().Name);
            _previous.Clear();
            _status = new(revision, [], StorageError, null);
        }
    }

    private async Task<double> ReadOutdoorAsync(double latitude, double longitude, CancellationToken ct)
    {
        using var client = clients.CreateClient(WeatherClient);
        var path = FormattableString.Invariant(
            $"v1/forecast?latitude={latitude}&longitude={longitude}&current=temperature_2m&temperature_unit=celsius");
        using var response = await client.GetAsync(path, ct);
        response.EnsureSuccessStatusCode();
        var forecast = await response.Content.ReadFromJsonAsync<OutdoorForecast>(ct);
        return forecast?.Current?.Temperature is double temperature && double.IsFinite(temperature)
            ? temperature : throw new InvalidDataException("Open-Meteo did not return a temperature.");
    }

    private sealed record OutdoorForecast(OutdoorConditions? Current);
    private sealed record OutdoorConditions([property: JsonPropertyName("temperature_2m")] double? Temperature);
}

internal sealed record ThermostatPollStatus(long? Revision, IReadOnlyCollection<long> FreshDevices, string? Error, string? WeatherError);
