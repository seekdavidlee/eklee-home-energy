namespace Eklee.HomeEnergy;

using System.Globalization;

internal enum HvacPeriod { Daily, Weekly, Monthly }

/// <summary>Estimated minutes by activity, or absent when no interval was covered.</summary>
internal sealed record HvacRuntimeResponse(double Heating, double Cooling, double Idle);

/// <summary>Home-local label and elapsed minutes in one report bucket.</summary>
internal sealed record HvacBucketResponse(string Label, double Minutes);

/// <summary>Runtime totals and bucket values, with temperatures in Celsius.</summary>
internal sealed record HvacSeriesResponse(long Id, string Name, HvacRuntimeResponse? Total,
    HvacRuntimeResponse?[] Runtime, double?[] IndoorCelsius);

/// <summary>Current-account history; all bucket arrays align with <see cref="Buckets"/>.</summary>
internal sealed record HvacReportResponse(DateOnly Date, string TimeZone, HvacBucketResponse[] Buckets,
    HvacSeriesResponse[] Devices, double?[] OutdoorCelsius);

internal sealed class HvacReportWindow
{
    private readonly DateTimeOffset[] _boundaries;

    private HvacReportWindow(DateTimeOffset[] boundaries, HvacBucketResponse[] buckets)
    {
        _boundaries = boundaries;
        Buckets = buckets;
    }

    internal DateTimeOffset Start => _boundaries[0];
    internal DateTimeOffset End => _boundaries[^1];
    internal HvacBucketResponse[] Buckets { get; }

    internal static HvacReportWindow Create(DateOnly date, HvacPeriod period, TimeZoneInfo zone)
    {
        var first = period switch
        {
            HvacPeriod.Weekly => date.AddDays(-((int)date.DayOfWeek + 6) % 7),
            HvacPeriod.Monthly => new(date.Year, date.Month, 1),
            _ => date,
        };
        var last = period switch
        {
            HvacPeriod.Weekly => first.AddDays(7),
            HvacPeriod.Monthly => first.AddMonths(1),
            _ => first.AddDays(1),
        };
        var end = StartOfDay(last);
        List<DateTimeOffset> boundaries = [];
        List<string> labels = [];
        if (period == HvacPeriod.Daily)
        {
            for (var hour = StartOfDay(first); hour < end; hour = hour.AddHours(1))
            {
                var local = TimeZoneInfo.ConvertTime(hour, zone);
                boundaries.Add(hour);
                var clockTime = local.DateTime;
                var repeated = zone.IsAmbiguousTime(clockTime) &&
                    zone.GetAmbiguousTimeOffsets(clockTime).All(offset => RoundTrips(clockTime, offset));
                labels.Add(local.ToString(repeated ? "HH:mm zzz" : "HH:mm", CultureInfo.InvariantCulture));
            }
        }
        else
        {
            for (var day = first; day < last; day = day.AddDays(1))
            {
                var start = StartOfDay(day);
                if (start >= StartOfDay(day.AddDays(1)))
                    continue;
                boundaries.Add(start);
                labels.Add(day.ToString("MMM d", CultureInfo.InvariantCulture));
            }
        }

        boundaries.Add(end);
        return new([.. boundaries], labels.Select((label, i) =>
            new HvacBucketResponse(label, (boundaries[i + 1] - boundaries[i]).TotalMinutes)).ToArray());

        DateTimeOffset StartOfDay(DateOnly day)
        {
            for (var local = day.ToDateTime(TimeOnly.MinValue); ; local = local.AddMinutes(1))
            {
                if (zone.IsAmbiguousTime(local))
                {
                    foreach (var offset in zone.GetAmbiguousTimeOffsets(local).OrderDescending())
                        if (RoundTrips(local, offset))
                            return new DateTimeOffset(local, offset).ToUniversalTime();
                }
                else
                {
                    var offset = zone.GetUtcOffset(local);
                    if (RoundTrips(local, offset))
                        return new DateTimeOffset(local, offset).ToUniversalTime();
                }
            }
        }

        // IsInvalidTime can miss part of a skipped calendar day; a nonexistent time cannot round-trip.
        bool RoundTrips(DateTime local, TimeSpan offset) =>
            TimeZoneInfo.ConvertTime(new DateTimeOffset(local, offset), zone).DateTime == local;
    }

    internal int FindBucket(DateTimeOffset time)
    {
        var index = Array.BinarySearch(_boundaries, time);
        return index < 0 ? ~index - 1 : index;
    }

    internal DateTimeOffset Boundary(int index) => _boundaries[index];
}

internal interface IHvacReports
{
    Task<HvacReportResponse> ReadAsync(DateOnly date, HvacPeriod period, TimeZoneInfo zone, CancellationToken cancellationToken);
}

internal sealed class HvacReports(HomeEnergyStore store) : IHvacReports
{
    public async Task<HvacReportResponse> ReadAsync(DateOnly date, HvacPeriod period, TimeZoneInfo zone,
        CancellationToken cancellationToken)
    {
        var window = HvacReportWindow.Create(date, period, zone);
        var count = window.Buckets.Length;
        var devices = new Dictionary<long, DeviceSeries>();
        var weather = new TemperatureAverage[count];
        DateTimeOffset? lastWeather = null;
        await foreach (var row in store.ReadHvacReportRowsAsync(window.Start, window.End, cancellationToken))
        {
            if (!devices.TryGetValue(row.Id, out var device))
            {
                device = new(row.Id, row.Name, count);
                devices.Add(row.Id, device);
            }

            if (row.Observed is not { } observed)
                continue;
            if (observed < window.End)
            {
                var bucket = window.FindBucket(observed);
                if (row.IndoorCelsius is { } indoor)
                    device.Indoor[bucket].Add(indoor);
                // Rows are time-ordered and devices in the same poll share one weather observation.
                if (row.OutdoorCelsius is { } outdoor && observed != lastWeather)
                {
                    weather[bucket].Add(outdoor);
                    lastWeather = observed;
                }
            }

            if (row.RuntimeStart is not { } start || row.RuntimeActivity is not { } activity)
                continue;
            if (start < window.Start)
                start = window.Start;
            for (var i = window.FindBucket(start); i < count && window.Boundary(i) < observed; i++)
            {
                var from = start > window.Boundary(i) ? start : window.Boundary(i);
                var to = observed < window.Boundary(i + 1) ? observed : window.Boundary(i + 1);
                var ticks = (to - from).Ticks;
                device.Runtime[i].Add(activity, ticks);
                device.Total.Add(activity, ticks);
            }
        }

        return new(date, zone.Id, window.Buckets,
            devices.Values.OrderBy(device => device.Name, StringComparer.OrdinalIgnoreCase).ThenBy(device => device.Id)
                .Select(device => device.ToResponse()).ToArray(),
            weather.Select(value => value.Average).ToArray());
    }

    private sealed class DeviceSeries(long id, string name, int count)
    {
        internal long Id { get; } = id;
        internal string Name { get; } = name;
        internal Runtime Total;
        internal Runtime[] Runtime { get; } = new Runtime[count];
        internal TemperatureAverage[] Indoor { get; } = new TemperatureAverage[count];

        internal HvacSeriesResponse ToResponse() => new(Id, Name, Total.ToResponse(),
            Runtime.Select(value => value.ToResponse()).ToArray(), Indoor.Select(value => value.Average).ToArray());
    }

    private struct Runtime
    {
        private long _heating;
        private long _cooling;
        private long _idle;

        internal void Add(HvacActivity activity, long ticks)
        {
            switch (activity)
            {
                case HvacActivity.Heating: _heating += ticks; break;
                case HvacActivity.Cooling: _cooling += ticks; break;
                case HvacActivity.Idle: _idle += ticks; break;
            }
        }

        internal readonly HvacRuntimeResponse? ToResponse() => _heating + _cooling + _idle == 0 ? null :
            new(TimeSpan.FromTicks(_heating).TotalMinutes, TimeSpan.FromTicks(_cooling).TotalMinutes,
                TimeSpan.FromTicks(_idle).TotalMinutes);
    }

    private struct TemperatureAverage
    {
        private double _sum;
        private int _count;

        internal readonly double? Average => _count == 0 ? null : _sum / _count;

        internal void Add(double value)
        {
            _sum += value;
            _count++;
        }
    }
}
