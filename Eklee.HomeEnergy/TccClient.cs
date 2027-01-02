namespace Eklee.HomeEnergy;

using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

internal enum HvacMode { EmergencyHeat, Heat, Off, Cool, Auto }
internal enum HvacActivity { Idle, Heating, Cooling }
internal sealed record HvacReading(double Temperature, string Unit, double? Humidity, HvacMode? Mode, HvacActivity? Activity);
internal sealed record HvacDevice(long Id, string Name);
internal sealed record HvacSample(HvacDevice Device, HvacReading? Reading);

internal sealed class TccClient(HttpClient client) : IDisposable
{
    private bool _signedIn;

    internal static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        ActivityHeadersPropagator = null,
    })
    {
        BaseAddress = new Uri("https://www.mytotalconnectcomfort.com/portal/"),
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 1024 * 1024,
    };

    internal async Task<HvacDevice[]> DiscoverAsync(NetworkCredential account, DateTimeOffset localNow, CancellationToken ct)
    {
        try
        {
            return await DiscoverCoreAsync(account, localNow, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized && _signedIn)
        {
            _signedIn = false;
            return await DiscoverCoreAsync(account, localNow, ct);
        }
    }

    private async Task<HvacDevice[]> DiscoverCoreAsync(NetworkCredential account, DateTimeOffset localNow, CancellationToken ct)
    {
        if (!_signedIn)
        {
            using var landing = await client.GetAsync("", ct);
            landing.EnsureSuccessStatusCode();
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["UserName"] = account.UserName,
                ["Password"] = account.Password,
                ["RememberMe"] = "false",
                ["timeOffset"] = (-localNow.Offset.TotalMinutes).ToString(CultureInfo.InvariantCulture),
            });
            using var login = await client.PostAsync("", form, ct);
            RejectRateLimit(login);
            if (login.StatusCode is not (HttpStatusCode.Found or HttpStatusCode.SeeOther))
                login.EnsureSuccessStatusCode();
        }

        var locations = await ReadAsync<Location?[]>(HttpMethod.Post, "Location/GetLocationListData?page=1&filter=", ct);
        var devices = locations.SelectMany(location => location?.Devices ?? throw new JsonException())
            .Select(device => device is { DeviceID: > 0, Name: { } name } && !string.IsNullOrWhiteSpace(name)
                ? new HvacDevice(device.DeviceID, name) : throw new JsonException())
            .DistinctBy(device => device.Id).ToArray();
        _signedIn = true;
        return devices;
    }

    internal async Task<HvacReading?> ReadDeviceAsync(long id, CancellationToken ct)
    {
        var status = await ReadAsync<DeviceStatus>(HttpMethod.Get,
            FormattableString.Invariant($"Device/CheckDataSession/{id}"), ct);
        if (!Flag(status.Success, true) || !Flag(status.DeviceLive, true) || !Flag(status.CommunicationLost, false) ||
            status.LatestData?.UiData is not { DispTemperature: double temperature, DisplayUnits: "F" or "C" } data ||
            !double.IsFinite(temperature))
            return null;

        var humidity = Flag(data.IndoorHumiditySensorAvailable, true) && Flag(data.IndoorHumiditySensorNotFault, true) &&
            Number(data.IndoorHumidity) is >= 0 and <= 100 and var percent ? percent : (double?)null;
        HvacMode? mode = Number(data.SystemSwitchPosition) switch
        {
            0 => HvacMode.EmergencyHeat, 1 => HvacMode.Heat, 2 => HvacMode.Off, 3 => HvacMode.Cool,
            4 or 5 => HvacMode.Auto, _ => null,
        };
        HvacActivity? activity = Number(data.EquipmentOutputStatus) switch
        {
            0 => HvacActivity.Idle, 1 => HvacActivity.Heating, 2 => HvacActivity.Cooling, _ => null,
        };
        return new(temperature, data.DisplayUnits, humidity, mode, activity);
    }

    private async Task<T> ReadAsync<T>(HttpMethod method, string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("X-Requested-With", "XMLHttpRequest");
        using var response = await client.SendAsync(request, ct);
        RejectRateLimit(response);
        if ((int)response.StatusCode is >= 300 and < 400 ||
            response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
            (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType == "text/html"))
            throw new HttpRequestException("TCC sign-in was not accepted.", null, HttpStatusCode.Unauthorized);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct) ?? throw new JsonException();
    }

    private static void RejectRateLimit(HttpResponseMessage response)
    {
        if (response.StatusCode == HttpStatusCode.TooManyRequests ||
            response.Headers.Location?.OriginalString.Contains("/Error/TooManyAttempts", StringComparison.OrdinalIgnoreCase) == true)
            throw new HttpRequestException("TCC rate limit reached.", null, HttpStatusCode.TooManyRequests);
    }

    internal static bool IsProviderFailure(Exception ex) =>
        ex is HttpRequestException or JsonException or IOException or OperationCanceledException;

    private static bool Flag(JsonElement value, bool expected) =>
        value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False) || Number(value) == (expected ? 1 : 0);

    private static double? Number(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Number when value.TryGetDouble(out var number) => number,
        JsonValueKind.String when double.TryParse(value.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture,
            out var number) => number,
        _ => null,
    };

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private sealed record Location(Device?[]? Devices);
    private sealed record Device(long DeviceID, string? Name);
    private sealed record DeviceStatus(JsonElement Success, JsonElement DeviceLive, JsonElement CommunicationLost, Latest? LatestData);
    private sealed record Latest(UiData? UiData);
    private sealed record UiData(double? DispTemperature, string? DisplayUnits, JsonElement IndoorHumidity,
        JsonElement IndoorHumiditySensorAvailable, JsonElement IndoorHumiditySensorNotFault,
        JsonElement SystemSwitchPosition, JsonElement EquipmentOutputStatus);

    public void Dispose() => client.Dispose();
}
