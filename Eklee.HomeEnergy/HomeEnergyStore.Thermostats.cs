namespace Eklee.HomeEnergy;

using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;

internal sealed record ThermostatSettings(long Revision, string? Account, bool Enabled, double? Latitude, double? Longitude);
internal sealed record LatestHvacReading(long Id, string Name, DateTimeOffset? Observed, HvacReading? Reading, double? OutdoorCelsius);
internal sealed record PreviousHvacReading(DateTimeOffset Observed, HvacActivity? Activity);
internal sealed record HvacReportRow(long Id, string Name, DateTimeOffset? Observed, double? IndoorCelsius,
    double? OutdoorCelsius, DateTimeOffset? RuntimeStart, HvacActivity? RuntimeActivity);

internal sealed partial class HomeEnergyStore
{
    internal async Task<ThermostatSettings> ReadThermostatSettingsAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision, account, enabled, latitude, longitude FROM thermostat_settings WHERE id = 1;";
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
            throw new InvalidDataException("Thermostat settings row is missing.");
        return new(reader.GetInt64(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2),
            ReadDouble(reader, 3), ReadDouble(reader, 4));
    }

    internal async Task<bool> WriteThermostatSettingsAsync(ThermostatSettings settings, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE thermostat_settings SET revision = revision + 1,
                account_generation = account_generation + (account IS NOT $account),
                account = $account, enabled = $enabled,
                latitude = $latitude, longitude = $longitude WHERE id = 1 AND revision = $revision;
            """;
        Add(command, "$account", settings.Account);
        Add(command, "$enabled", settings.Enabled);
        Add(command, "$latitude", settings.Latitude);
        Add(command, "$longitude", settings.Longitude);
        Add(command, "$revision", settings.Revision);
        return await command.ExecuteNonQueryAsync(ct) == 1;
    }

    internal async Task<bool> SaveHvacPollAsync(long revision, DateTimeOffset observed, IReadOnlyList<HvacSample> samples,
        double? outdoor, IReadOnlyDictionary<long, PreviousHvacReading> previous, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = connection.BeginTransaction();
        await using var guard = connection.CreateCommand();
        guard.Transaction = transaction;
        guard.CommandText = """
            SELECT account_generation FROM thermostat_settings WHERE id = 1 AND revision = $revision AND enabled = 1;
            """;
        Add(guard, "$revision", revision);
        if (await guard.ExecuteScalarAsync(ct) is not long accountGeneration)
            return false;

        await using var device = connection.CreateCommand();
        device.Transaction = transaction;
        device.CommandText = """
            INSERT INTO hvac_devices (id, name, account_generation) VALUES ($id, $name, $generation)
            ON CONFLICT (id) DO UPDATE SET name = excluded.name, account_generation = excluded.account_generation
                WHERE name <> excluded.name OR account_generation <> excluded.account_generation;
            """;
        var id = device.Parameters.AddWithValue("$id", 0L);
        var name = device.Parameters.AddWithValue("$name", "");
        Add(device, "$generation", accountGeneration);

        await using var reading = connection.CreateCommand();
        reading.Transaction = transaction;
        reading.CommandText = """
            INSERT INTO hvac_readings (device_id, observed, temperature, unit, humidity, mode, activity,
                outdoor_celsius, runtime_start, runtime_activity, account_generation)
            VALUES ($id, $observed, $temperature, $unit, $humidity, $mode, $activity, $outdoor, $start, $runtime, $generation);
            """;
        var readingId = reading.Parameters.AddWithValue("$id", 0L);
        Add(reading, "$observed", observed.ToUnixTimeMilliseconds());
        Add(reading, "$outdoor", outdoor);
        Add(reading, "$generation", accountGeneration);
        var temperature = reading.Parameters.AddWithValue("$temperature", 0d);
        var unit = reading.Parameters.AddWithValue("$unit", "");
        var humidity = reading.Parameters.AddWithValue("$humidity", DBNull.Value);
        var mode = reading.Parameters.AddWithValue("$mode", DBNull.Value);
        var activity = reading.Parameters.AddWithValue("$activity", DBNull.Value);
        var runtimeStart = reading.Parameters.AddWithValue("$start", DBNull.Value);
        var runtimeActivity = reading.Parameters.AddWithValue("$runtime", DBNull.Value);
        foreach (var sample in samples)
        {
            id.Value = sample.Device.Id;
            name.Value = sample.Device.Name;
            await device.ExecuteNonQueryAsync(ct);
            if (sample.Reading is not { } value)
                continue;
            readingId.Value = id.Value;
            temperature.Value = value.Temperature;
            unit.Value = value.Unit;
            humidity.Value = DbValue(value.Humidity);
            mode.Value = DbValue((int?)value.Mode);
            activity.Value = DbValue((int?)value.Activity);
            var bounded = value.Activity.HasValue && previous.TryGetValue(sample.Device.Id, out var prior) &&
                prior.Activity.HasValue && prior.Observed.ToUnixTimeMilliseconds() < observed.ToUnixTimeMilliseconds() &&
                observed - prior.Observed <= ThermostatCollector.Freshness;
            var interval = bounded ? previous[sample.Device.Id] : null;
            runtimeStart.Value = DbValue(interval?.Observed.ToUnixTimeMilliseconds());
            runtimeActivity.Value = DbValue((int?)interval?.Activity);
            await reading.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return true;
    }

    internal async Task<LatestHvacReading[]> ReadLatestHvacAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.id, d.name, r.observed, r.temperature, r.unit, r.humidity, r.mode, r.activity, r.outdoor_celsius
            FROM thermostat_settings s
            JOIN hvac_devices d ON d.account_generation = s.account_generation
            LEFT JOIN hvac_readings r ON r.device_id = d.id AND r.observed =
                (SELECT MAX(recent.observed) FROM hvac_readings recent
                    WHERE recent.device_id = d.id AND recent.account_generation = d.account_generation)
            WHERE s.id = 1
            ORDER BY d.name, d.id;
            """;
        await using var reader = await command.ExecuteReaderAsync(ct);
        var readings = new List<LatestHvacReading>();
        while (await reader.ReadAsync(ct))
        {
            var observed = reader.IsDBNull(2) ? (DateTimeOffset?)null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2));
            readings.Add(new(reader.GetInt64(0), reader.GetString(1), observed, observed is null ? null :
                ReadHvacReading(reader), ReadDouble(reader, 8)));
        }
        return readings.ToArray();
    }

    internal async Task<(long Revision, bool Enabled, IReadOnlyList<ThermostatHistoryDeviceResponse> Devices)>
        ReadThermostatHistoryAsync(CancellationToken cancellationToken, int samplesPerDevice = 3)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.id, d.name, r.observed, r.temperature, r.unit, r.humidity, r.mode, r.activity, r.outdoor_celsius,
                s.enabled, s.revision
            FROM thermostat_settings s
            LEFT JOIN hvac_devices d ON s.enabled = 1 AND d.account_generation = s.account_generation
            LEFT JOIN hvac_readings r ON r.rowid IN (
                SELECT recent.rowid FROM hvac_readings recent
                WHERE recent.device_id = d.id AND recent.account_generation = d.account_generation
                ORDER BY recent.observed DESC LIMIT $samplesPerDevice
            )
            WHERE s.id = 1
            ORDER BY d.name, d.id, r.observed DESC;
            """;
        Add(command, "$samplesPerDevice", samplesPerDevice);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
            throw new InvalidDataException("Thermostat settings row is missing.");

        var enabled = reader.GetBoolean(9);
        var revision = reader.GetInt64(10);
        var devices = new List<ThermostatHistoryDeviceResponse>();
        List<ThermostatSampleResponse> readings = [];
        do
        {
            if (reader.IsDBNull(0))
                break;
            var id = reader.GetInt64(0);
            if (devices.Count == 0 || devices[^1].Id != id)
            {
                readings = [];
                devices.Add(new(id, reader.GetString(1), readings));
            }
            if (!reader.IsDBNull(2))
                readings.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)),
                    ReadHvacReading(reader), ReadDouble(reader, 8)));
        } while (await reader.ReadAsync(cancellationToken));

        return (revision, enabled, devices);
    }

    internal async Task<bool> IsThermostatRevisionCurrentAsync(long revision, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT revision FROM thermostat_settings WHERE id = 1;";
        return await command.ExecuteScalarAsync(ct) is long current
            ? current == revision
            : throw new InvalidDataException("Thermostat settings row is missing.");
    }

    internal async IAsyncEnumerable<HvacReportRow> ReadHvacReportRowsAsync(DateTimeOffset start, DateTimeOffset end,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT d.id, d.name, r.observed, r.temperature, r.unit, r.outdoor_celsius, r.runtime_start, r.runtime_activity
            FROM thermostat_settings s
            JOIN hvac_devices d ON d.account_generation = s.account_generation
            LEFT JOIN hvac_readings r ON r.device_id = d.id AND r.account_generation = d.account_generation
                AND r.observed >= $start AND r.observed < $lookahead
                AND (r.observed < $end OR r.runtime_start < $end)
            WHERE s.id = 1
            ORDER BY r.observed, d.id;
            """;
        Add(command, "$start", start.ToUnixTimeMilliseconds());
        Add(command, "$end", end.ToUnixTimeMilliseconds());
        Add(command, "$lookahead", (end + ThermostatCollector.Freshness).ToUnixTimeMilliseconds());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var id = reader.GetInt64(0);
            var name = reader.GetString(1);
            if (reader.IsDBNull(2))
            {
                yield return new(id, name, null, null, null, null, null);
                continue;
            }

            var indoor = reader.GetDouble(3);
            if (reader.GetString(4) == "F")
                indoor = (indoor - 32) * 5 / 9;
            yield return new(id, name, DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2)), indoor,
                ReadDouble(reader, 5), reader.IsDBNull(6) ? null : DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(6)),
                reader.IsDBNull(7) ? null : (HvacActivity)reader.GetInt32(7));
        }
    }

    private static HvacReading ReadHvacReading(SqliteDataReader reader) =>
        new(reader.GetDouble(3), reader.GetString(4), ReadDouble(reader, 5),
            reader.IsDBNull(6) ? null : (HvacMode)reader.GetInt32(6),
            reader.IsDBNull(7) ? null : (HvacActivity)reader.GetInt32(7));

    private static double? ReadDouble(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetDouble(ordinal);

    private static object DbValue(object? value) => value ?? DBNull.Value;
    private static void Add(SqliteCommand command, string name, object? value) =>
        command.Parameters.AddWithValue(name, DbValue(value));
}
