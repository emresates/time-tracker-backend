using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Services;
using Xunit;

namespace LifeTracker.UnitTests;

public sealed class AnalyticsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 12, 0, 0, TimeSpan.Zero);

    private static AnalyticsEntry Entry(string start, string end, long? duration = null, Guid? project = null,
        Guid? category = null, params string[] tags)
    {
        var started = DateTimeOffset.Parse(start);
        var ended = DateTimeOffset.Parse(end);
        return new(Guid.NewGuid(), project, category, tags, started, ended,
            duration ?? (long)(ended - started).TotalSeconds);
    }

    private static AnalyticsSession Session(string start, long focus, long breaks, int completed, int interrupted,
        Guid? project = null, Guid? category = null) =>
        new(Guid.NewGuid(), project, category, DateTimeOffset.Parse(start), focus, breaks, completed, interrupted);

    private static AnalyticsParameters Parameters(string from, string to, string zone = "UTC", string? bucket = null,
        int? weekStartsOn = null, Guid[]? projects = null, Guid[]? categories = null, string[]? tags = null) =>
        AnalyticsCalculator.Parameters(new AnalyticsQuery
        {
            From = DateOnly.Parse(from), To = DateOnly.Parse(to), TimeZone = zone, Bucket = bucket, WeekStartsOn = weekStartsOn,
            ProjectIds = projects, CategoryIds = categories, Tags = tags
        });

    private static AnalyticsReport Report(AnalyticsParameters parameters, AnalyticsEntry[] entries,
        AnalyticsSession[]? sessions = null, DateTimeOffset? now = null) =>
        AnalyticsCalculator.Compute(entries, sessions ?? [], parameters, now ?? Now);

    [Fact]
    public void PausedEntrySpreadsItsSecondsProportionallyAcrossDaysAndHours()
    {
        // Two wall-clock hours with one tracked hour: every wall-clock second carries half a tracked second.
        var entry = Entry("2026-03-02T23:30:00Z", "2026-03-03T01:30:00Z", 3600);
        var report = Report(Parameters("2026-03-02", "2026-03-03"), [entry]);

        Assert.Equal(3600, report.Totals.Seconds);
        Assert.Equal(1, report.Totals.Entries);
        Assert.Equal(2, report.Totals.ActiveDays);
        Assert.Equal(1800, report.Totals.AveragePerDay);
        Assert.Equal("day", report.Bucket);
        Assert.Equal([900L, 2700L], report.Trend.Select(x => x.Seconds));
        Assert.Equal([1, 0], report.Trend.Select(x => x.Entries));
        Assert.Equal(900, report.Hourly.Matrix[1][23]);   // Monday 23:00
        Assert.Equal(1800, report.Hourly.Matrix[2][0]);   // Tuesday 00:00
        Assert.Equal(900, report.Hourly.Matrix[2][1]);
        Assert.Equal(0, report.Hourly.PeakHour);
        Assert.Equal(2, report.Hourly.PeakWeekday);
        Assert.Equal(new AnalyticsPartsOfDay(2700, 0, 0, 900), report.Hourly.PartsOfDay);
        // Day one starts at 23:30 and runs past midnight (1440); day two starts "at 0" and ends at 01:30.
        Assert.Equal((1410 + 0) / 2, report.Averages.AverageStartMinute);
        Assert.Equal((1440 + 90) / 2, report.Averages.AverageEndMinute);
        Assert.Equal(3600, report.Averages.AverageEntrySeconds);
        Assert.Equal(900, report.Averages.PerWeekday[1]);
        Assert.Equal(2700, report.Averages.PerWeekday[2]);
    }

    [Fact]
    public void EntryCountsOnlyTimeInsideTheRange()
    {
        var entry = Entry("2026-03-01T22:00:00Z", "2026-03-02T02:00:00Z");
        var report = Report(Parameters("2026-03-02", "2026-03-02"), [entry]);
        Assert.Equal(7200, report.Totals.Seconds);
        Assert.Equal(7200, report.Totals.PreviousSeconds);
        Assert.Equal(0, report.Totals.Change);
        Assert.Equal(1, report.Totals.Entries);
        Assert.Equal(0, Assert.Single(report.Trend).Entries); // started before the range
        Assert.Equal(0, report.Averages.AverageStartMinute);
        Assert.Equal(0, report.Averages.AverageEntrySeconds);
    }

    [Fact]
    public void SpringForwardDayInBerlinHas23HoursAndNoTwoOClock()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var start = AnalyticsCalculator.LocalMidnight(new DateOnly(2026, 3, 29), zone);
        var end = AnalyticsCalculator.LocalMidnight(new DateOnly(2026, 3, 30), zone);
        Assert.Equal(DateTimeOffset.Parse("2026-03-28T23:00:00Z"), start);
        Assert.Equal(DateTimeOffset.Parse("2026-03-29T22:00:00Z"), end);

        var report = Report(Parameters("2026-03-29", "2026-03-29", "Europe/Berlin"),
            [new(Guid.NewGuid(), null, null, [], start, end, 23 * 3600)]);
        Assert.Equal(23 * 3600, report.Totals.Seconds);
        Assert.Equal(0, report.Hourly.ByHour[2]);
        Assert.Equal(3600, report.Hourly.ByHour[1]);
        Assert.Equal(3600, report.Hourly.ByHour[3]);
        Assert.Equal(23 * 3600, report.Hourly.Matrix[0].Sum()); // Sunday
        Assert.Equal(1440, report.Averages.AverageEndMinute);
    }

    [Fact]
    public void FallBackDayInNewYorkHas25HoursAndCountsOneOClockTwice()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var start = AnalyticsCalculator.LocalMidnight(new DateOnly(2026, 11, 1), zone);
        var end = AnalyticsCalculator.LocalMidnight(new DateOnly(2026, 11, 2), zone);
        Assert.Equal(TimeSpan.FromHours(25), end - start);

        // A paused entry: 25 wall-clock hours with 12.5 tracked hours.
        var report = Report(Parameters("2026-11-01", "2026-11-01", "America/New_York"),
            [new(Guid.NewGuid(), null, null, [], start.AddHours(-1), end, 13 * 3600)]);
        Assert.Equal(12 * 3600 + 1800, report.Totals.Seconds);
        Assert.Equal(1800, report.Totals.PreviousSeconds);
        Assert.Equal(3600, report.Hourly.ByHour[1]);
        Assert.Equal(1800, report.Hourly.ByHour[0]);
        Assert.Equal(1, report.Hourly.PeakHour);
    }

    [Fact]
    public void MissingLocalMidnightMapsToTheFirstInstantAfterIt()
    {
        // Chile starts DST at local midnight, so 00:00 does not exist on that day; find such a day generically.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("America/Santiago");
        var day = Enumerable.Range(0, 366).Select(i => new DateOnly(2026, 1, 1).AddDays(i))
            .First(x => zone.IsInvalidTime(x.ToDateTime(TimeOnly.MinValue)));
        var midnight = AnalyticsCalculator.LocalMidnight(day, zone);
        Assert.Equal(day, AnalyticsCalculator.LocalDate(midnight, zone));
        Assert.Equal(day.AddDays(-1), AnalyticsCalculator.LocalDate(midnight.AddTicks(-1), zone));
        Assert.Equal(1, TimeZoneInfo.ConvertTime(midnight, zone).Hour);
    }

    [Fact]
    public void WeekBucketsFollowWeekStartsOn()
    {
        AnalyticsEntry[] entries =
        [
            Entry("2026-03-07T10:00:00Z", "2026-03-07T11:00:00Z"), // Saturday
            Entry("2026-03-08T10:00:00Z", "2026-03-08T12:00:00Z"), // Sunday
        ];
        var sunday = Report(Parameters("2026-03-04", "2026-03-20", bucket: "week", weekStartsOn: 0), entries);
        Assert.Equal([new DateOnly(2026, 3, 1), new(2026, 3, 8), new(2026, 3, 15)], sunday.Trend.Select(x => x.Start));
        Assert.Equal([3600L, 7200L, 0L], sunday.Trend.Select(x => x.Seconds));
        Assert.Equal([1, 1, 0], sunday.Trend.Select(x => x.Entries));

        var monday = Report(Parameters("2026-03-04", "2026-03-20", bucket: "WEEK"), entries);
        Assert.Equal(1, monday.WeekStartsOn);
        Assert.Equal([new DateOnly(2026, 3, 2), new(2026, 3, 9), new(2026, 3, 16)], monday.Trend.Select(x => x.Start));
        Assert.Equal([10800L, 0L, 0L], monday.Trend.Select(x => x.Seconds));

        var months = Report(Parameters("2026-01-15", "2026-03-10", bucket: "month"), entries);
        Assert.Equal([new DateOnly(2026, 1, 1), new(2026, 2, 1), new(2026, 3, 1)], months.Trend.Select(x => x.Start));
        Assert.Equal(new DateOnly(2026, 3, 2), months.Records.BestWeek!.Start);
        Assert.Equal(new AnalyticsPeriod(new DateOnly(2026, 3, 8), 7200),
            Report(Parameters("2026-03-01", "2026-03-31", weekStartsOn: 0), entries).Records.BestWeek);
    }

    [Theory]
    [InlineData(31, "day")]
    [InlineData(32, "week")]
    [InlineData(183, "week")]
    [InlineData(184, "month")]
    public void DefaultBucketDependsOnTheSpan(int days, string bucket)
    {
        var from = new DateOnly(2026, 1, 1);
        Assert.Equal(bucket, Parameters(from.ToString("yyyy-MM-dd"), from.AddDays(days - 1).ToString("yyyy-MM-dd")).Bucket);
    }

    [Fact]
    public void ChangeAndBreakdownsCompareWithThePreviousRange()
    {
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        AnalyticsEntry[] entries =
        [
            Entry("2026-03-10T09:00:00Z", "2026-03-10T10:00:00Z", category: a),
            Entry("2026-03-11T09:00:00Z", "2026-03-11T09:30:00Z"),
            Entry("2026-03-08T09:00:00Z", "2026-03-08T09:30:00Z", category: a),
            Entry("2026-03-09T09:00:00Z", "2026-03-09T09:20:00Z", category: b),
            Entry("2026-03-07T09:00:00Z", "2026-03-07T10:00:00Z", category: b), // before the previous range
        ];
        var report = Report(Parameters("2026-03-10", "2026-03-11"), entries);
        Assert.Equal(5400, report.Totals.Seconds);
        Assert.Equal(3000, report.Totals.PreviousSeconds);
        Assert.Equal(0.8, report.Totals.Change);
        Assert.Equal(2, report.Totals.Days);
        Assert.Equal(2700, report.Totals.AveragePerActiveDay);

        Assert.Equal([a, null, b], report.Categories.Select(x => x.Id));
        Assert.Equal(new AnalyticsBreakdown(a, 3600, 1800, 1, 0.6667), report.Categories[0]);
        Assert.Equal(new AnalyticsBreakdown(null, 1800, 0, null, 0.3333), report.Categories[1]);
        Assert.Equal(new AnalyticsBreakdown(b, 0, 1200, -1, 0), report.Categories[2]);
        var none = Assert.Single(report.Projects);
        Assert.Null(none.Id);
        Assert.Equal(1, none.Share);

        var empty = Report(Parameters("2026-03-10", "2026-03-11"), [entries[1]]);
        Assert.Null(empty.Totals.Change);
    }

    [Fact]
    public void StreaksAndRecordsAreAllTimeAndPerLocalDay()
    {
        AnalyticsEntry[] entries =
        [
            Entry("2026-11-20T10:00:00Z", "2026-11-20T11:00:00Z"),
            Entry("2026-11-21T10:00:00Z", "2026-11-21T12:00:00Z"),
            Entry("2026-11-22T10:00:00Z", "2026-11-22T12:00:00Z"),
            Entry("2026-11-24T10:00:00Z", "2026-11-24T10:10:00Z"),
            Entry("2026-11-25T23:00:00Z", "2026-11-26T00:30:00Z"),
            Entry("2026-11-27T08:00:00Z", "2026-11-27T08:00:00Z", 0), // empty: no active day
        ];
        var parameters = Parameters("2026-11-25", "2026-11-25");
        var report = Report(parameters, entries, now: DateTimeOffset.Parse("2026-11-26T12:00:00Z"));
        var records = report.Records;
        Assert.Equal(3, records.LongestStreakDays);
        Assert.Equal(3, records.CurrentStreakDays); // 24, 25, 26 ending today
        Assert.Equal(new AnalyticsDay(new DateOnly(2026, 11, 21), 7200), records.BestDay); // tie with the 22nd: earliest wins
        Assert.Equal(new AnalyticsPeriod(new DateOnly(2026, 11, 16), 18000), records.BestWeek);
        Assert.Equal(new AnalyticsPeriod(new DateOnly(2026, 11, 1), 5 * 3600 + 600 + 5400), records.BestMonth);
        Assert.Equal(5 * 3600 + 600 + 5400, records.TotalSeconds);
        Assert.Equal(6, records.TotalEntries);
        Assert.Equal(new DateOnly(2026, 11, 20), records.FirstEntryDate);
        Assert.Equal(entries[1].Id, records.LongestEntry!.Id);
        Assert.Equal(7200, records.LongestEntry.Seconds);

        Assert.Equal(3, Report(parameters, entries, now: DateTimeOffset.Parse("2026-11-27T12:00:00Z")).Records.CurrentStreakDays);
        Assert.Equal(0, Report(parameters, entries, now: DateTimeOffset.Parse("2026-11-28T12:00:00Z")).Records.CurrentStreakDays);
        // In Istanbul (UTC+3) the 25th 23:00Z entry falls entirely on the 26th.
        var istanbul = Report(Parameters("2026-11-25", "2026-11-25", "Europe/Istanbul"), entries, now: DateTimeOffset.Parse("2026-11-26T12:00:00Z"));
        Assert.Equal(1, istanbul.Records.CurrentStreakDays);
        Assert.Equal(0, istanbul.Totals.Seconds);

        var none = Report(parameters, []);
        Assert.Null(none.Records.LongestEntry);
        Assert.Null(none.Records.BestDay);
        Assert.Null(none.Records.FirstEntryDate);
        Assert.Equal(0, none.Records.CurrentStreakDays);
        Assert.Null(none.Averages.AverageStartMinute);
        Assert.Null(none.Hourly.PeakHour);
    }

    [Fact]
    public void AveragesUseFirstStartAndLastEndOfEachActiveDay()
    {
        AnalyticsEntry[] entries =
        [
            Entry("2026-03-02T09:15:00Z", "2026-03-02T10:00:00Z"),
            Entry("2026-03-02T13:00:00Z", "2026-03-02T17:45:30Z"),
            Entry("2026-03-03T08:00:00Z", "2026-03-03T09:00:00Z"),
            Entry("2026-03-04T07:00:00Z", "2026-03-04T07:30:00Z", 0), // no tracked time: not counted
        ];
        var report = Report(Parameters("2026-03-02", "2026-03-08"), entries);
        Assert.Equal((555 + 480) / 2 + 1, report.Averages.AverageStartMinute); // 517.5 rounds away from zero
        Assert.Equal((1065 + 540) / 2 + 1, report.Averages.AverageEndMinute);   // 802.5
        Assert.Equal(2, report.Totals.ActiveDays);
        Assert.Equal(4, report.Totals.Entries);
        Assert.Equal(5858, report.Averages.AverageEntrySeconds); // (2700 + 17130 + 3600 + 0) / 4 = 5857.5
        Assert.Equal(2700 + 17130, report.Averages.PerWeekday[1]);
        Assert.Equal(0, report.Averages.PerWeekday[0]);
    }

    [Fact]
    public void PomodoroNumbersCombineSessionsAndTaggedEntries()
    {
        AnalyticsEntry[] entries =
        [
            Entry("2026-03-02T09:00:00Z", "2026-03-02T09:25:00Z", tags: "Pomodoro"),
            Entry("2026-03-02T09:30:00Z", "2026-03-02T09:55:00Z", tags: ["pomodoro", "work"]),
            Entry("2026-03-03T14:00:00Z", "2026-03-03T14:25:00Z", tags: "POMODORO"),
            Entry("2026-03-05T14:00:00Z", "2026-03-05T14:25:00Z", tags: "pomodoro"),
            Entry("2026-03-04T10:00:00Z", "2026-03-04T12:00:00Z", tags: "work"),
        ];
        AnalyticsSession[] sessions =
        [
            Session("2026-03-02T09:00:00Z", 3000, 300, 2, 0),
            Session("2026-03-03T14:00:00Z", 1500, 0, 1, 1),
            Session("2026-03-05T14:00:00Z", 1500, 0, 0, 1),
            Session("2026-03-09T14:00:00Z", 1500, 0, 1, 0), // outside the range
        ];
        var pomodoro = Report(Parameters("2026-03-02", "2026-03-08"), entries, sessions).Pomodoro;
        Assert.Equal(3, pomodoro.Sessions);
        Assert.Equal(3, pomodoro.CompletedRounds);
        Assert.Equal(2, pomodoro.InterruptedRounds);
        Assert.Equal(0.6, pomodoro.CompletionRate);
        Assert.Equal(6000, pomodoro.FocusSeconds);
        Assert.Equal(300, pomodoro.BreakSeconds);
        Assert.Equal(2000, pomodoro.AverageSessionFocusSeconds);
        Assert.Equal(1, pomodoro.AverageRoundsPerSession);
        Assert.Equal(3, pomodoro.ActiveDays);
        Assert.Equal(2, pomodoro.LongestStreakDays);
        Assert.Equal(new AnalyticsDay(new DateOnly(2026, 3, 2), 3000), pomodoro.BestDay);
        Assert.Equal(3000, pomodoro.ByHour[9]);
        Assert.Equal(3000, pomodoro.ByHour[14]);
        Assert.Equal(0.4545, pomodoro.ShareOfTotal); // 6000 / 13200

        var empty = Report(Parameters("2026-03-02", "2026-03-08"), [], []).Pomodoro;
        Assert.Null(empty.CompletionRate);
        Assert.Null(empty.BestDay);
        Assert.Equal(0, empty.AverageRoundsPerSession);
        Assert.Equal(0, empty.ShareOfTotal);
    }

    [Fact]
    public void FiltersAreAndedAcrossKindsAndTagsIgnoreSessions()
    {
        Guid project = Guid.NewGuid(), other = Guid.NewGuid(), category = Guid.NewGuid();
        AnalyticsEntry[] entries =
        [
            Entry("2026-03-02T09:00:00Z", "2026-03-02T10:00:00Z", project: project, category: category, tags: "Deep"),
            Entry("2026-03-02T11:00:00Z", "2026-03-02T11:30:00Z", project: project, tags: "deep"),
            Entry("2026-03-02T12:00:00Z", "2026-03-02T12:10:00Z", project: other, category: category, tags: "deep"),
            Entry("2026-03-02T13:00:00Z", "2026-03-02T13:05:00Z", project: project, category: category),
        ];
        AnalyticsSession[] sessions =
        [
            Session("2026-03-02T09:00:00Z", 1500, 0, 1, 0, project, category),
            Session("2026-03-02T12:00:00Z", 600, 0, 1, 0, other, category),
        ];
        Assert.Equal(3600 + 1800 + 300, Report(Parameters("2026-03-02", "2026-03-02", projects: [project]), entries).Totals.Seconds);
        Assert.Equal(3600 + 600 + 300, Report(Parameters("2026-03-02", "2026-03-02", categories: [category]), entries).Totals.Seconds);
        Assert.Equal(3600 + 1800 + 600, Report(Parameters("2026-03-02", "2026-03-02", tags: ["DEEP"]), entries).Totals.Seconds);

        var combined = Report(Parameters("2026-03-02", "2026-03-02", projects: [project], categories: [category], tags: [" deep "]),
            entries, sessions);
        Assert.Equal(3600, combined.Totals.Seconds);
        Assert.Equal(1, combined.Records.TotalEntries);
        Assert.Equal(1, combined.Pomodoro.Sessions);
        Assert.Equal(2, Report(Parameters("2026-03-02", "2026-03-02", tags: ["nothing"]), entries, sessions).Pomodoro.Sessions);
        Assert.Equal(0, Report(Parameters("2026-03-02", "2026-03-02", projects: [Guid.NewGuid()]), entries, sessions).Pomodoro.Sessions);
    }

    [Theory]
    [InlineData("2026-03-02", "2026-03-01", "UTC", null, null)]
    [InlineData("2026-01-01", "2029-01-05", "UTC", null, null)]
    [InlineData("2026-01-01", "2026-01-02", "Mars/Olympus", null, null)]
    [InlineData("2026-01-01", "2026-01-02", "", null, null)]
    [InlineData("2026-01-01", "2026-01-02", "UTC", "year", null)]
    [InlineData("2026-01-01", "2026-01-02", "UTC", null, 7)]
    [InlineData("1969-12-31", "2026-01-02", "UTC", null, null)]
    public void InvalidParametersAreValidationErrors(string from, string to, string zone, string? bucket, int? weekStartsOn)
    {
        var error = Assert.Throws<ApiException>(() => Parameters(from, to, zone, bucket, weekStartsOn));
        Assert.Equal("validation_error", error.Code);
    }

    [Fact]
    public void LongestAllowedRangeIsAccepted()
    {
        var parameters = Parameters("2026-01-01", new DateOnly(2026, 1, 1).AddDays(AnalyticsCalculator.MaxDays - 1).ToString("yyyy-MM-dd"));
        Assert.Equal(AnalyticsCalculator.MaxDays, parameters.Days);
        Assert.Equal("month", parameters.Bucket);
    }
}
