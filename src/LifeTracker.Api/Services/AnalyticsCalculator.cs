using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;

namespace LifeTracker.Api.Services;

/// <summary>The slice of a time entry the report needs.</summary>
public sealed record AnalyticsEntry(Guid Id, Guid? ProjectId, Guid? CategoryId, string[] Tags,
    DateTimeOffset StartedAt, DateTimeOffset EndedAt, long DurationSeconds);

/// <summary>The slice of a pomodoro session the report needs.</summary>
public sealed record AnalyticsSession(Guid Id, Guid? ProjectId, Guid? CategoryId, DateTimeOffset StartedAt,
    long FocusSeconds, long BreakSeconds, int CompletedRounds, int InterruptedRounds);

public sealed record AnalyticsParameters(DateOnly From, DateOnly To, string TimeZoneId, TimeZoneInfo TimeZone, string Bucket,
    int WeekStartsOn, IReadOnlyCollection<Guid> ProjectIds, IReadOnlyCollection<Guid> CategoryIds, IReadOnlyCollection<string> Tags)
{
    public int Days => To.DayNumber - From.DayNumber + 1;
}

/// <summary>
/// Pure report computation over plain data. The mobile app computes the same report offline, so every definition here
/// is part of the contract:
/// <list type="bullet">
/// <item>The range R is [local midnight of From, local midnight of To + 1 day); the previous range P is the same number
/// of local days right before From. A local midnight that does not exist (DST gap) maps to the first instant after it;
/// one that exists twice maps to the first occurrence.</item>
/// <item>An entry contributes DurationSeconds × overlap / (EndedAt − StartedAt) to an interval (0 if EndedAt ≤ StartedAt),
/// so paused timer entries spread their tracked seconds evenly over their wall-clock interval.</item>
/// <item>Sums are kept unrounded; every seconds field is rounded to whole seconds (away from zero) at the end, ratios
/// to 4 decimals from the unrounded sums. "Best" and "peak" values exist only if some unrounded value is above zero;
/// they compare the rounded values and the earliest date or lowest index wins ties.</item>
/// </list>
/// </summary>
public static class AnalyticsCalculator
{
    public const int MaxDays = 1100;
    public const string PomodoroTag = "pomodoro";
    private static readonly DateOnly FirstDate = new(1970, 1, 1);
    private static readonly DateOnly LastDate = new(2200, 12, 31);
    private static readonly string[] Buckets = ["day", "week", "month"];

    /// <summary>Validates the query; throws a validation error for a missing or invalid value.</summary>
    public static AnalyticsParameters Parameters(AnalyticsQuery query)
    {
        if (query.From is not { } from || query.To is not { } to)
            throw ApiException.Invalid("from and to are required (yyyy-MM-dd).");
        if (from < FirstDate || to > LastDate)
            throw ApiException.Invalid("from and to must be between 1970-01-01 and 2200-12-31.");
        if (to < from)
            throw ApiException.Invalid("to must be on or after from.");
        var days = to.DayNumber - from.DayNumber + 1;
        if (days > MaxDays)
            throw ApiException.Invalid($"The range can cover at most {MaxDays} days.");

        var zoneId = query.TimeZone?.Trim();
        if (string.IsNullOrEmpty(zoneId) || zoneId.Length > 100 || !TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var zone))
            throw ApiException.Invalid("timeZone must be a valid IANA time zone id.");

        string bucket;
        if (string.IsNullOrWhiteSpace(query.Bucket))
            bucket = days <= 31 ? "day" : days <= 183 ? "week" : "month";
        else
            bucket = Buckets.FirstOrDefault(x => string.Equals(x, query.Bucket.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw ApiException.Invalid("bucket must be day, week or month.");

        var weekStartsOn = query.WeekStartsOn ?? 1;
        if (weekStartsOn is < 0 or > 6)
            throw ApiException.Invalid("weekStartsOn must be between 0 (Sunday) and 6 (Saturday).");

        var tags = (query.Tags ?? []).Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return new(from, to, zoneId, zone, bucket, weekStartsOn,
            (query.ProjectIds ?? []).Distinct().ToArray(), (query.CategoryIds ?? []).Distinct().ToArray(), tags);
    }

    /// <summary>Instant (UTC) at which the local calendar day starts.</summary>
    public static DateTimeOffset LocalMidnight(DateOnly date, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        if (zone.IsInvalidTime(local))
            return FirstInstantAtOrAfter(local, zone);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    public static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    public static DateOnly WeekStart(DateOnly date, int weekStartsOn) =>
        date.AddDays(-(((int)date.DayOfWeek - weekStartsOn + 7) % 7));

    public static DateOnly MonthStart(DateOnly date) => new(date.Year, date.Month, 1);

    public static AnalyticsReport Compute(IEnumerable<AnalyticsEntry> allEntries, IEnumerable<AnalyticsSession> allSessions,
        AnalyticsParameters p, DateTimeOffset now)
    {
        var zone = p.TimeZone;
        var days = p.Days;
        var dayStarts = new DateTimeOffset[days + 1];
        for (var i = 0; i <= days; i++)
            dayStarts[i] = LocalMidnight(p.From.AddDays(i), zone);
        var rangeStart = dayStarts[0];
        var rangeEnd = dayStarts[days];
        var previousStart = LocalMidnight(p.From.AddDays(-days), zone);

        var entries = allEntries.Where(x => Matches(x, p)).ToList();
        var sessions = allSessions.Where(x => Matches(x.ProjectId, x.CategoryId, p)
            && x.StartedAt >= rangeStart && x.StartedAt < rangeEnd).ToList();

        var daySeconds = new double[days];
        var pomodoroDaySeconds = new double[days];
        var firstStart = new int?[days];
        var lastEnd = new int?[days];
        var matrix = new double[7, 24];
        var pomodoroByHour = new double[24];
        var categories = new Dictionary<Guid, double[]>();
        var projects = new Dictionary<Guid, double[]>();
        var trendKeys = BucketStarts(p);
        var trendIndex = trendKeys.Select((start, index) => (start, index)).ToDictionary(x => x.start, x => x.index);
        var trendEntries = new int[trendKeys.Count];
        var overlapping = 0;
        double previousTotal = 0;
        long rangeEntryDurations = 0;
        var rangeEntryCount = 0;

        foreach (var entry in entries)
        {
            if (entry.StartedAt < rangeEnd && entry.EndedAt > rangeStart)
                overlapping++;
            if (entry.StartedAt >= rangeStart && entry.StartedAt < rangeEnd)
            {
                rangeEntryDurations += entry.DurationSeconds;
                rangeEntryCount++;
                if (trendIndex.TryGetValue(BucketStart(LocalDate(entry.StartedAt, zone), p), out var bucket))
                    trendEntries[bucket]++;
            }

            var rate = Rate(entry);
            if (rate <= 0)
                continue;
            var previous = rate * OverlapSeconds(entry.StartedAt, entry.EndedAt, previousStart, rangeStart);
            previousTotal += previous;
            Add(categories, entry.CategoryId, 1, previous);
            Add(projects, entry.ProjectId, 1, previous);

            var from = Max(entry.StartedAt, rangeStart);
            var to = Min(entry.EndedAt, rangeEnd);
            if (from >= to)
                continue;
            var pomodoro = entry.Tags.Any(x => string.Equals(x, PomodoroTag, StringComparison.OrdinalIgnoreCase));
            var touched = new HashSet<int>();
            foreach (var (start, end, local) in HourPieces(from, to, zone))
            {
                var seconds = rate * (end - start).TotalSeconds;
                var day = DateOnly.FromDateTime(local).DayNumber - p.From.DayNumber;
                if (day < 0 || day >= days || seconds <= 0)
                    continue;
                daySeconds[day] += seconds;
                matrix[(int)local.DayOfWeek, local.Hour] += seconds;
                Add(categories, entry.CategoryId, 0, seconds);
                Add(projects, entry.ProjectId, 0, seconds);
                if (pomodoro)
                {
                    pomodoroDaySeconds[day] += seconds;
                    pomodoroByHour[local.Hour] += seconds;
                }
                touched.Add(day);
            }

            foreach (var day in touched)
            {
                var startMinute = entry.StartedAt < dayStarts[day] ? 0 : MinuteOfDay(entry.StartedAt, zone);
                var endMinute = entry.EndedAt >= dayStarts[day + 1] ? 1440 : MinuteOfDay(entry.EndedAt, zone);
                firstStart[day] = firstStart[day] is { } first ? Math.Min(first, startMinute) : startMinute;
                lastEnd[day] = lastEnd[day] is { } last ? Math.Max(last, endMinute) : endMinute;
            }
        }

        var total = daySeconds.Sum();
        var activeDays = daySeconds.Count(x => x > 0);
        var totals = new AnalyticsTotals(Round(total), Round(previousTotal), Change(total, previousTotal), overlapping, activeDays, days,
            Round(total / days), activeDays == 0 ? 0 : Round(total / activeDays));

        var trendSeconds = new double[trendKeys.Count];
        for (var day = 0; day < days; day++)
            trendSeconds[trendIndex[BucketStart(p.From.AddDays(day), p)]] += daySeconds[day];
        var trend = trendKeys.Select((start, i) => new AnalyticsTrendPoint(start, Round(trendSeconds[i]), trendEntries[i])).ToArray();

        var pomodoroFocus = pomodoroDaySeconds.Sum();
        var completed = sessions.Sum(x => x.CompletedRounds);
        var interrupted = sessions.Sum(x => x.InterruptedRounds);
        var pomodoroReport = new AnalyticsPomodoro(
            sessions.Count, completed, interrupted,
            completed + interrupted == 0 ? null : Ratio((double)completed / (completed + interrupted)),
            Round(pomodoroFocus), sessions.Sum(x => x.BreakSeconds),
            sessions.Count == 0 ? 0 : Round(sessions.Average(x => (double)x.FocusSeconds)),
            sessions.Count == 0 ? 0 : Ratio(sessions.Average(x => (double)x.CompletedRounds)),
            pomodoroDaySeconds.Count(x => x > 0), LongestRun(pomodoroDaySeconds.Select(x => x > 0)),
            Best(Enumerable.Range(0, days).Select(i => (p.From.AddDays(i), pomodoroDaySeconds[i])), (date, seconds) => new AnalyticsDay(date, seconds)),
            pomodoroByHour.Select(Round).ToArray(),
            total > 0 ? Ratio(pomodoroFocus / total) : 0);

        var perWeekdaySum = new double[7];
        var perWeekdayCount = new int[7];
        for (var day = 0; day < days; day++)
        {
            var weekday = (int)p.From.AddDays(day).DayOfWeek;
            perWeekdaySum[weekday] += daySeconds[day];
            perWeekdayCount[weekday]++;
        }
        var activeIndexes = Enumerable.Range(0, days).Where(i => daySeconds[i] > 0).ToArray();
        var averages = new AnalyticsAverages(
            Enumerable.Range(0, 7).Select(i => perWeekdayCount[i] == 0 ? 0 : Round(perWeekdaySum[i] / perWeekdayCount[i])).ToArray(),
            rangeEntryCount == 0 ? 0 : Round((double)rangeEntryDurations / rangeEntryCount),
            activeIndexes.Length == 0 ? null : (int)Round(activeIndexes.Average(i => (double)firstStart[i]!.Value)),
            activeIndexes.Length == 0 ? null : (int)Round(activeIndexes.Average(i => (double)lastEnd[i]!.Value)));

        var byHour = new double[24];
        var byWeekday = new double[7];
        for (var weekday = 0; weekday < 7; weekday++)
            for (var hour = 0; hour < 24; hour++)
            {
                byHour[hour] += matrix[weekday, hour];
                byWeekday[weekday] += matrix[weekday, hour];
            }
        var hourly = new AnalyticsHourly(
            Enumerable.Range(0, 7).Select(w => Enumerable.Range(0, 24).Select(h => Round(matrix[w, h])).ToArray()).ToArray(),
            byHour.Select(Round).ToArray(), Peak(byHour), Peak(byWeekday),
            new(Round(byHour[..6].Sum()), Round(byHour[6..12].Sum()), Round(byHour[12..18].Sum()), Round(byHour[18..].Sum())));

        return new(p.From, p.To, p.TimeZoneId, p.Bucket, p.WeekStartsOn, totals, trend,
            Breakdown(categories, total), Breakdown(projects, total), pomodoroReport, Records(entries, p, now), averages, hourly);
    }

    /// <summary>All-time records over the filtered entries, by local day.</summary>
    private static AnalyticsRecords Records(List<AnalyticsEntry> entries, AnalyticsParameters p, DateTimeOffset now)
    {
        var zone = p.TimeZone;
        var perDay = new SortedDictionary<DateOnly, double>();
        foreach (var entry in entries)
        {
            var rate = Rate(entry);
            if (rate <= 0)
                continue;
            var t = entry.StartedAt;
            while (t < entry.EndedAt)
            {
                var date = LocalDate(t, zone);
                var next = LocalMidnight(date.AddDays(1), zone);
                if (next <= t)
                    next = t.AddMinutes(1);
                if (next > entry.EndedAt)
                    next = entry.EndedAt;
                perDay[date] = perDay.GetValueOrDefault(date) + rate * (next - t).TotalSeconds;
                t = next;
            }
        }

        var active = perDay.Where(x => x.Value > 0).Select(x => x.Key).ToHashSet();
        var longest = 0;
        foreach (var date in active)
        {
            if (active.Contains(date.AddDays(-1)))
                continue;
            var run = 0;
            while (active.Contains(date.AddDays(run)))
                run++;
            longest = Math.Max(longest, run);
        }
        var today = LocalDate(now, zone);
        var end = active.Contains(today) ? today : today.AddDays(-1);
        var current = 0;
        while (active.Contains(end.AddDays(-current)))
            current++;

        var longestEntry = entries.OrderByDescending(x => x.DurationSeconds).ThenBy(x => x.StartedAt).ThenBy(x => x.Id.ToString(), StringComparer.Ordinal)
            .Select(x => new AnalyticsLongestEntry(x.Id, x.DurationSeconds, x.StartedAt)).FirstOrDefault();
        var days = perDay.Select(x => (x.Key, x.Value)).ToArray();
        return new(
            longestEntry,
            Best(days, (date, seconds) => new AnalyticsDay(date, seconds)),
            Best(Group(days, x => WeekStart(x, p.WeekStartsOn)), (start, seconds) => new AnalyticsPeriod(start, seconds)),
            Best(Group(days, MonthStart), (start, seconds) => new AnalyticsPeriod(start, seconds)),
            longest, current,
            entries.Sum(x => x.DurationSeconds), entries.Count,
            entries.Count == 0 ? null : LocalDate(entries.Min(x => x.StartedAt), zone));
    }

    /// <summary>
    /// Splits [from, to) at local hour boundaries and at UTC offset changes. Each piece lies in one local hour; Local
    /// is the wall-clock time at the start of the piece.
    /// </summary>
    public static IEnumerable<(DateTimeOffset Start, DateTimeOffset End, DateTime Local)> HourPieces(
        DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        var t = from.ToUniversalTime();
        while (t < to)
        {
            var offset = zone.GetUtcOffset(t);
            var local = DateTime.SpecifyKind(t.UtcDateTime + offset, DateTimeKind.Unspecified);
            var hour = new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0, DateTimeKind.Unspecified);
            var next = new DateTimeOffset(DateTime.SpecifyKind(hour.AddHours(1) - offset, DateTimeKind.Utc));
            if (zone.GetUtcOffset(next.AddTicks(-1)) != offset)
                next = OffsetChange(t, next, zone, offset);
            if (next > to)
                next = to;
            yield return (t, next, local);
            t = next;
        }
    }

    private static bool Matches(AnalyticsEntry entry, AnalyticsParameters p) =>
        Matches(entry.ProjectId, entry.CategoryId, p) &&
        (p.Tags.Count == 0 || entry.Tags.Any(tag => p.Tags.Contains(tag.Trim(), StringComparer.OrdinalIgnoreCase)));

    private static bool Matches(Guid? project, Guid? category, AnalyticsParameters p) =>
        (p.ProjectIds.Count == 0 || (project is { } projectId && p.ProjectIds.Contains(projectId))) &&
        (p.CategoryIds.Count == 0 || (category is { } categoryId && p.CategoryIds.Contains(categoryId)));

    /// <summary>Tracked seconds per wall-clock second of the entry.</summary>
    private static double Rate(AnalyticsEntry entry)
    {
        var span = (entry.EndedAt - entry.StartedAt).TotalSeconds;
        return span <= 0 ? 0 : entry.DurationSeconds / span;
    }

    private static double OverlapSeconds(DateTimeOffset start, DateTimeOffset end, DateTimeOffset from, DateTimeOffset to)
    {
        var a = Max(start, from);
        var b = Min(end, to);
        return b > a ? (b - a).TotalSeconds : 0;
    }

    private static int MinuteOfDay(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.Hour * 60 + local.Minute;
    }

    private static List<DateOnly> BucketStarts(AnalyticsParameters p)
    {
        var starts = new List<DateOnly>();
        for (var start = BucketStart(p.From, p); start <= p.To; start = NextBucket(start, p.Bucket))
            starts.Add(start);
        return starts;
    }

    private static DateOnly BucketStart(DateOnly date, AnalyticsParameters p) => p.Bucket switch
    {
        "week" => WeekStart(date, p.WeekStartsOn),
        "month" => MonthStart(date),
        _ => date
    };

    private static DateOnly NextBucket(DateOnly start, string bucket) => bucket switch
    {
        "week" => start.AddDays(7),
        "month" => start.AddMonths(1),
        _ => start.AddDays(1)
    };

    private static void Add(Dictionary<Guid, double[]> totals, Guid? key, int slot, double seconds)
    {
        if (seconds <= 0)
            return;
        var id = key ?? Guid.Empty;
        if (!totals.TryGetValue(id, out var values))
            totals[id] = values = new double[2];
        values[slot] += seconds;
    }

    /// <summary>Sorted by rounded seconds, then rounded previous seconds (both descending), then id (none first).</summary>
    private static AnalyticsBreakdown[] Breakdown(Dictionary<Guid, double[]> totals, double total) => totals
        .Where(x => x.Value[0] > 0 || x.Value[1] > 0)
        .Select(x => new AnalyticsBreakdown(x.Key == Guid.Empty ? null : x.Key, Round(x.Value[0]), Round(x.Value[1]),
            Change(x.Value[0], x.Value[1]), total > 0 ? Ratio(x.Value[0] / total) : 0))
        .OrderByDescending(x => x.Seconds).ThenByDescending(x => x.PreviousSeconds)
        .ThenBy(x => x.Id is null ? "" : x.Id.Value.ToString(), StringComparer.Ordinal)
        .ToArray();

    private static IEnumerable<(DateOnly, double)> Group(IEnumerable<(DateOnly Date, double Seconds)> days, Func<DateOnly, DateOnly> key) =>
        days.GroupBy(x => key(x.Date)).Select(g => (g.Key, g.Sum(x => x.Seconds)));

    /// <summary>The period with the most rounded seconds among periods with time; the earliest wins ties.</summary>
    private static T? Best<T>(IEnumerable<(DateOnly Start, double Seconds)> periods, Func<DateOnly, long, T> create) where T : class
    {
        (DateOnly Start, long Seconds)? best = null;
        foreach (var (start, seconds) in periods.Where(x => x.Seconds > 0).OrderBy(x => x.Start))
        {
            var rounded = Round(seconds);
            if (best is null || rounded > best.Value.Seconds)
                best = (start, rounded);
        }
        return best is { } value ? create(value.Start, value.Seconds) : null;
    }

    /// <summary>Index with the most rounded seconds; the lowest index wins ties; null when nothing was tracked.</summary>
    private static int? Peak(double[] values)
    {
        if (!values.Any(x => x > 0))
            return null;
        var rounded = values.Select(Round).ToArray();
        return Array.IndexOf(rounded, rounded.Max());
    }

    private static int LongestRun(IEnumerable<bool> days)
    {
        int longest = 0, run = 0;
        foreach (var active in days)
        {
            run = active ? run + 1 : 0;
            longest = Math.Max(longest, run);
        }
        return longest;
    }

    private static double? Change(double current, double previous) => previous > 0 ? Ratio((current - previous) / previous) : null;

    private static long Round(double value) => (long)Math.Round(value, MidpointRounding.AwayFromZero);

    private static double Ratio(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    /// <summary>First instant whose UTC offset differs from <paramref name="offset"/>, within (from, to).</summary>
    private static DateTimeOffset OffsetChange(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, TimeSpan offset)
    {
        long low = from.UtcTicks, high = to.UtcTicks - 1;
        while (high - low > 1)
        {
            var middle = low + (high - low) / 2;
            if (zone.GetUtcOffset(new DateTimeOffset(middle, TimeSpan.Zero)) == offset)
                low = middle;
            else
                high = middle;
        }
        return new DateTimeOffset(high, TimeSpan.Zero);
    }

    /// <summary>First instant whose local wall-clock time is at or after <paramref name="local"/> (used for times in a DST gap).</summary>
    private static DateTimeOffset FirstInstantAtOrAfter(DateTime local, TimeZoneInfo zone)
    {
        // UTC offsets lie within ±14 hours, so local(low) < local and local(high) ≥ local.
        long low = DateTime.SpecifyKind(local, DateTimeKind.Utc).AddHours(-15).Ticks;
        long high = DateTime.SpecifyKind(local, DateTimeKind.Utc).AddHours(15).Ticks;
        while (high - low > 1)
        {
            var middle = low + (high - low) / 2;
            var instant = new DateTimeOffset(middle, TimeSpan.Zero);
            if (TimeZoneInfo.ConvertTime(instant, zone).DateTime >= local)
                high = middle;
            else
                low = middle;
        }
        return new DateTimeOffset(high, TimeSpan.Zero);
    }
}
