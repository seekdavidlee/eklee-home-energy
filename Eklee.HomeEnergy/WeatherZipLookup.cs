namespace Eklee.HomeEnergy;

using System.Text.Json.Serialization;

/// <summary>A city and state with representative coordinates for the requested ZIP code.</summary>
internal sealed record WeatherLocationResponse(string City, string State, double Latitude, double Longitude);

internal interface IWeatherZipLookup
{
    Task<WeatherLocationResponse[]> FindAsync(string zip, CancellationToken ct);
}

internal sealed class WeatherZipLookup(HttpClient client) : IWeatherZipLookup
{
    /// <inheritdoc/>
    public async Task<WeatherLocationResponse[]> FindAsync(string zip, CancellationToken ct)
    {
        using var message = await client.GetAsync($"v1/search?name={zip}&countryCode=US&count=100", ct);
        message.EnsureSuccessStatusCode();
        var response = await message.Content.ReadFromJsonAsync<LookupResponse>(ct)
            ?? throw new InvalidDataException("Open-Meteo did not return a ZIP lookup response.");
        var matches = (response.Results ?? [])
            .OfType<LookupResult>()
            .Where(item => item.CountryCode == "US" && item.Postcodes?.Contains(zip) == true);
        return matches.Select(item =>
        {
            if (string.IsNullOrWhiteSpace(item.Name) || string.IsNullOrWhiteSpace(item.Admin1) ||
                item.Latitude is not (>= -90 and <= 90) || item.Longitude is not (>= -180 and <= 180))
                throw new InvalidDataException("Open-Meteo returned incomplete ZIP location details.");
            return new WeatherLocationResponse(item.Name, item.Admin1, item.Latitude.Value, item.Longitude.Value);
        }).Distinct().ToArray();
    }

    private sealed record LookupResponse(LookupResult?[]? Results);
    private sealed record LookupResult(string? Name, string? Admin1, double? Latitude, double? Longitude,
        string[]? Postcodes, [property: JsonPropertyName("country_code")] string? CountryCode);
}
