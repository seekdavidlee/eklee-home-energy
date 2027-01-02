namespace Eklee.HomeEnergy.Tests;

using System.Net;
using System.Text;
using Eklee.HomeEnergy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

public sealed class ThermostatCollectorTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("home-energy-thermostat-");
    private static readonly CancellationToken Ct = CancellationToken.None;

    /// <summary>Verifies account replacement hides old devices and samples without removing them from storage.</summary>
    [Fact]
    public async Task GivenSavedReadings_WhenAccountIsReplaced_OnlyNewAccountHistoryIsVisible()
    {
        var database = Path.Combine(_root.FullName, "accounts.db");
        var store = new HomeEnergyStore(database);
        await store.InitializeAsync(Ct);
        var settings = await store.ReadThermostatSettingsAsync(Ct);
        Assert.True(await store.WriteThermostatSettingsAsync(settings with { Account = "account-a", Enabled = true }, Ct));
        settings = await store.ReadThermostatSettingsAsync(Ct);
        var observed = DateTimeOffset.UnixEpoch;
        var sample = new HvacSample(new HvacDevice(1, "Shared ID"), new HvacReading(68, "F", null, null, null));
        Assert.True(await store.SaveHvacPollAsync(settings.Revision, observed,
            [sample, sample with { Device = new HvacDevice(2, "Old thermostat") }], null,
            new Dictionary<long, PreviousHvacReading>(), Ct));

        Assert.True(await store.WriteThermostatSettingsAsync(settings with { Account = "account-b", Enabled = false }, Ct));
        settings = await store.ReadThermostatSettingsAsync(Ct);
        Assert.Empty(await store.ReadLatestHvacAsync(Ct));
        Assert.True(await store.WriteThermostatSettingsAsync(settings with { Enabled = true }, Ct));
        settings = await store.ReadThermostatSettingsAsync(Ct);
        Assert.Empty((await store.ReadThermostatHistoryAsync(Ct)).Devices);
        Assert.True(await store.SaveHvacPollAsync(settings.Revision, observed.AddMinutes(1), [sample], null,
            new Dictionary<long, PreviousHvacReading>(), Ct));

        Assert.True(await store.WriteThermostatSettingsAsync(settings with { Latitude = 45, Longitude = -122 }, Ct));
        var history = Assert.Single((await store.ReadThermostatHistoryAsync(Ct)).Devices);
        Assert.Equal(1, history.Id);
        Assert.Equal(observed.AddMinutes(1), Assert.Single(history.Readings).Observed);

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString());
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM hvac_readings WHERE observed = 0;";
        Assert.Equal(2L, await command.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task PartialProviderAndWeatherFailuresPreserveReadingsAndDoNotBridgeGapsOrRestarts()
    {
        var database = Path.Combine(_root.FullName, "test.db");
        var store = new HomeEnergyStore(database);
        await store.InitializeAsync(Ct);
        var account = new ThermostatAccount(DataProtectionProvider.Create(_root, options => options.SetApplicationName("test")));
        var settings = await store.ReadThermostatSettingsAsync(Ct);
        var protectedAccount = account.Protect("synthetic-login", "synthetic-password");
        Assert.DoesNotContain("synthetic-password", protectedAccount);
        Assert.True(await store.WriteThermostatSettingsAsync(settings with
        {
            Account = protectedAccount, Enabled = true, Latitude = 45, Longitude = -122,
        }, Ct));
        var clock = new TestClock();
        var provider = new Provider();
        using var collector = Create(store, account, provider, clock);
        await collector.PollAsync(Ct);
        var first = await store.ReadLatestHvacAsync(Ct);
        Assert.Equal(2, first.Length);
        Assert.Equal(HvacActivity.Heating, first[0].Reading?.Activity);
        Assert.Equal(12, first[0].OutdoorCelsius);

        clock.Advance();
        provider.Partial = true;
        provider.WeatherUnavailable = true;
        await collector.PollAsync(Ct);
        var partial = await store.ReadLatestHvacAsync(Ct);
        Assert.Equal(clock.GetUtcNow(), partial[0].Observed);
        Assert.Null(partial[0].Reading?.Activity);
        Assert.Null(partial[0].OutdoorCelsius);
        Assert.Equal(first[1], partial[1]);
        Assert.DoesNotContain(2L, collector.Status.FreshDevices);
        Assert.NotNull(collector.Status.Error);
        Assert.NotNull(collector.Status.WeatherError);

        clock.Advance();
        provider.Partial = false;
        provider.WeatherUnavailable = false;
        provider.ProviderUnavailable = true;
        await collector.PollAsync(Ct);
        Assert.Equal(partial, await store.ReadLatestHvacAsync(Ct));
        Assert.Empty(collector.Status.FreshDevices);

        clock.Advance();
        provider.ProviderUnavailable = false;
        await collector.PollAsync(Ct);
        Assert.Null(collector.Status.Error);
        Assert.Null(collector.Status.WeatherError);
        Assert.Equal(2, collector.Status.FreshDevices.Count);
        Assert.Equal(1, provider.Logins);

        clock.Advance();
        await collector.PollAsync(Ct);
        clock.Advance();
        var reopened = new HomeEnergyStore(database);
        var reopenedAccount = new ThermostatAccount(
            DataProtectionProvider.Create(_root, options => options.SetApplicationName("test")));
        using var restarted = Create(reopened, reopenedAccount, provider, clock);
        Assert.Empty(restarted.Status.FreshDevices);
        await restarted.PollAsync(Ct);
        Assert.Equal(2, restarted.Status.FreshDevices.Count);
        Assert.Equal(2, provider.Logins);

        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString());
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT runtime_activity FROM hvac_readings WHERE device_id = 2 ORDER BY observed;";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.True(reader.IsDBNull(0)); // First sample.
        Assert.True(await reader.ReadAsync(Ct));
        Assert.True(reader.IsDBNull(0)); // Recovery after a missing sample.
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal((int)HvacActivity.Heating, reader.GetInt32(0));
        Assert.True(await reader.ReadAsync(Ct));
        Assert.True(reader.IsDBNull(0)); // Restart never estimates the gap.
        Assert.False(await reader.ReadAsync(Ct));
    }

    [Fact]
    public async Task StorageFailureIsVisibleAndDoesNotMakeAnUnstoredSampleFresh()
    {
        var database = Path.Combine(_root.FullName, "test.db");
        var store = new HomeEnergyStore(database);
        await store.InitializeAsync(Ct);
        var account = new ThermostatAccount(new EphemeralDataProtectionProvider());
        var settings = await store.ReadThermostatSettingsAsync(Ct);
        Assert.True(await store.WriteThermostatSettingsAsync(settings with
        {
            Account = account.Protect("test", "test"), Enabled = true,
        }, Ct));
        var clock = new TestClock();
        using var collector = Create(store, account, new Provider(), clock);
        await using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database }.ToString());
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER reject_sample BEFORE INSERT ON hvac_readings
            BEGIN SELECT RAISE(ABORT, 'test write failure'); END;
            """;
        await command.ExecuteNonQueryAsync(Ct);
        await collector.PollAsync(Ct);
        Assert.Equal(ThermostatCollector.StorageError, collector.Status.Error);
        Assert.Empty(collector.Status.FreshDevices);
        Assert.Empty(await store.ReadLatestHvacAsync(Ct));

        command.CommandText = "DROP TRIGGER reject_sample;";
        await command.ExecuteNonQueryAsync(Ct);
        clock.Advance();
        await collector.PollAsync(Ct);
        Assert.Null(collector.Status.Error);
        Assert.Equal(2, (await store.ReadLatestHvacAsync(Ct)).Length);
    }

    private static ThermostatCollector Create(HomeEnergyStore store, ThermostatAccount account, Provider provider, TestClock clock) =>
        new(store, account, () => new TccClient(provider.CreateClient("tcc")), provider,
            clock, NullLogger<ThermostatCollector>.Instance);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _root.Delete(recursive: true);
    }

    internal sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _time = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _time;
        internal void Advance() => Advance(TimeSpan.FromMinutes(5));
        internal void Advance(TimeSpan elapsed) => _time += elapsed;
    }

    internal sealed class Provider : IHttpClientFactory
    {
        internal bool Partial { get; set; }
        internal bool NoDevices { get; set; }
        internal bool ProviderUnavailable { get; set; }
        internal bool WeatherUnavailable { get; set; }
        internal int Logins { get; private set; }
        public HttpClient CreateClient(string name) =>
            new(new Handler(this)) { BaseAddress = new Uri("https://fake-provider.invalid/") };

        private sealed class Handler(Provider provider) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var path = request.RequestUri!.AbsolutePath;
                if (path == "/" && request.Method == HttpMethod.Post)
                {
                    provider.Logins++;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found));
                }
                if (path.StartsWith("/Location/", StringComparison.Ordinal) && provider.ProviderUnavailable)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                var body = path switch
                {
                    "/" => "{}",
                    "/Location/GetLocationListData" when provider.NoDevices => "[]",
                    "/Location/GetLocationListData" => """[{"Devices":[{"DeviceID":1,"Name":"Downstairs"},{"DeviceID":2,"Name":"Upstairs"}]}]""",
                    "/Device/CheckDataSession/1" when provider.Partial =>
                        """{"success":true,"deviceLive":true,"communicationLost":false,"latestData":{"uiData":{"DispTemperature":69,"DisplayUnits":"F"}}}""",
                    "/Device/CheckDataSession/2" when provider.Partial => """{"deviceLive":false}""",
                    "/Device/CheckDataSession/1" or "/Device/CheckDataSession/2" =>
                        """{"success":true,"deviceLive":1,"communicationLost":0,"latestData":{"uiData":{"DispTemperature":"68","DisplayUnits":"F","EquipmentOutputStatus":1,"SystemSwitchPosition":1,"IndoorHumiditySensorAvailable":true,"IndoorHumiditySensorNotFault":true,"IndoorHumidity":40}}}""",
                    "/v1/forecast" when provider.WeatherUnavailable => """{"current":{}}""",
                    "/v1/forecast" => """{"current":{"temperature_2m":12}}""",
                    _ => throw new InvalidOperationException($"Unexpected request: {path}"),
                };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json"),
                });
            }
        }
    }

}
