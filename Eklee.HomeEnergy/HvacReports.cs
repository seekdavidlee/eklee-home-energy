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
    private HvacReportWindow(Segment[] segments, HvacBucketResponse[] buckets, DateTimeOffset emptyBoundary)
    {
        Segments = segments;
        Buckets = buckets;
        Start = segments.Length == 0 ? emptyBoundary : segments[0].Start;
        End = segments.Length == 0 ? emptyBoundary : segments[^1].End;
    }

    internal readonly record struct Segment(DateTimeOffset Start, DateTimeOffset End, int Bucket);

    internal DateTimeOffset Start { get; }
    internal DateTimeOffset End { get; }
    internal HvacBucketResponse[] Buckets { get; }
    internal Segment[] Segments { get; }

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
        var localStart = first.ToDateTime(TimeOnly.MinValue);
        var localEnd = last.ToDateTime(TimeOnly.MinValue);
        var maxOffset = TimeSpan.FromHours(14);
        var scanStart = new DateTimeOffset(localStart, maxOffset).ToUniversalTime();
        var scanEnd = new DateTimeOffset(localEnd, -maxOffset).ToUniversalTime();
        List<(DateTimeOffset Start, DateTimeOffset End, DateTimeOffset Local)> slices = [];
        var runStart = scanStart;
        var offset = zone.GetUtcOffset(runStart);
        // System time-zone transitions are separated by more than one hour.
        for (var probe = scanStart; probe < scanEnd;)
        {
            var next = probe.AddHours(1);
            var nextOffset = zone.GetUtcOffset(next);
            if (nextOffset != offset)
            {
                var transition = FindOffsetChange(probe, next, offset);
                AddSlices(runStart, transition);
                runStart = transition;
                offset = nextOffset;
            }
            probe = next;
        }
        AddSlices(runStart, scanEnd);

        if (period == HvacPeriod.Daily)
        {
            var repeatedHours = slices.GroupBy(slice => slice.Local.Hour).Where(group => group.Count() > 1)
                .Select(group => group.Key).ToHashSet();
            return new(slices.Select((slice, i) => new Segment(slice.Start, slice.End, i)).ToArray(),
                slices.Select(slice => new HvacBucketResponse(
                    slice.Local.ToString(repeatedHours.Contains(slice.Local.Hour) ? "HH:mm zzz" : "HH:mm",
                        CultureInfo.InvariantCulture), (slice.End - slice.Start).TotalMinutes)).ToArray(), scanStart);
        }

        // A rollback across midnight can give one date multiple disjoint slices.
        var days = slices.GroupBy(slice => slice.Local.Date).OrderBy(group => group.Key).ToArray();
        var bucketByDay = days.Select((day, i) => (day.Key, Index: i)).ToDictionary(day => day.Key, day => day.Index);
        return new(slices.Select(slice => new Segment(slice.Start, slice.End, bucketByDay[slice.Local.Date])).ToArray(),
            days.Select(day => new HvacBucketResponse(day.Key.ToString("MMM d", CultureInfo.InvariantCulture),
                day.Sum(slice => (slice.End - slice.Start).Ticks) / (double)TimeSpan.TicksPerMinute)).ToArray(), scanStart);

        void AddSlices(DateTimeOffset from, DateTimeOffset to)
        {
            var firstAtOffset = new DateTimeOffset(localStart, offset);
            var lastAtOffset = new DateTimeOffset(localEnd, offset);
            var start = from > firstAtOffset ? from : firstAtOffset;
            var end = to < lastAtOffset ? to : lastAtOffset;
            while (start < end)
            {
                var local = start.ToOffset(offset);
                var nextLocal = period == HvacPeriod.Daily
                    ? local.Date.AddHours(local.Hour + 1)
                    : local.Date.AddDays(1);
                var next = new DateTimeOffset(nextLocal, offset);
                if (next > end)
                    next = end;
                slices.Add((start, next, local));
                start = next;
            }
        }

        DateTimeOffset FindOffsetChange(DateTimeOffset before, DateTimeOffset after, TimeSpan previousOffset)
        {
            var low = before.UtcTicks;
            var high = after.UtcTicks;
            while (high - low > 1)
            {
                var middle = low + (high - low) / 2;
                if (zone.GetUtcOffset(new DateTimeOffset(middle, TimeSpan.Zero)) == previousOffset)
                    low = middle;
                else
                    high = middle;
            }
            return new(high, TimeSpan.Zero);
        }
    }

    // Finds the first segment that could contain or follow this instant, including across gaps.
    internal int FindSegment(DateTimeOffset time)
    {
        var low = 0;
        var high = Segments.Length;
        while (low < high)
        {
            var middle = low + (high - low) / 2;
            if (Segments[middle].End <= time)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }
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
            var segmentIndex = window.FindSegment(observed);
            if (segmentIndex < window.Segments.Length && window.Segments[segmentIndex].Start <= observed)
            {
                var bucket = window.Segments[segmentIndex].Bucket;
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
            for (var i = window.FindSegment(start); i < window.Segments.Length && window.Segments[i].Start < observed; i++)
            {
                var segment = window.Segments[i];
                var from = start > segment.Start ? start : segment.Start;
                var to = observed < segment.End ? observed : segment.End;
                var ticks = (to - from).Ticks;
                device.Runtime[segment.Bucket].Add(activity, ticks);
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
