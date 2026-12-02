using LifeTracker.Api.Common;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Xunit;

namespace LifeTracker.UnitTests;

public sealed class EntryDurationTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static TimeEntry Manual() => new() { Source = TimeEntrySource.Manual };

    // 09:00–10:00 with 40 minutes tracked (20 minutes paused).
    private static TimeEntry Timer() => new()
    {
        Source = TimeEntrySource.Timer, StartedAt = Start, EndedAt = Start.AddHours(1), DurationSeconds = 2400
    };

    [Fact]
    public void ManualEntriesDefaultToTheSpanAndAcceptAnExplicitDurationWithinIt()
    {
        Assert.Equal(3600, WorkService.EntryDuration(Manual(), Start, Start.AddHours(1), null));
        Assert.Equal(1800, WorkService.EntryDuration(Manual(), Start, Start.AddHours(1), 1800));
        Assert.Equal(3600, WorkService.EntryDuration(Manual(), Start, Start.AddHours(1), 3600));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(3601)]
    public void ManualDurationsOutsideTheSpanAreRejected(long duration)
    {
        var error = Assert.Throws<ApiException>(() => WorkService.EntryDuration(Manual(), Start, Start.AddHours(1), duration));
        Assert.Equal("validation_error", error.Code);
    }

    [Fact]
    public void UnchangedTimerEntriesKeepTheirDuration()
    {
        Assert.Equal(2400, WorkService.EntryDuration(Timer(), Start, Start.AddHours(1), null));
        Assert.Equal(2400, WorkService.EntryDuration(Timer(), Start, Start.AddHours(1), 2400));
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start, Start.AddHours(1), 2000));
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start, Start.AddHours(1), 2401));
    }

    [Fact]
    public void NarrowedTimerEntriesScaleProportionallyOrTakeAnExplicitDurationThatDoesNotGrow()
    {
        // Half of the interval keeps half of the tracked time.
        Assert.Equal(1200, WorkService.EntryDuration(Timer(), Start, Start.AddMinutes(30), null));
        Assert.Equal(800, WorkService.EntryDuration(Timer(), Start.AddMinutes(40), Start.AddHours(1), null));
        // Floor of 2400 * 7 / 3600.
        Assert.Equal(4, WorkService.EntryDuration(Timer(), Start, Start.AddSeconds(7), null));
        Assert.Equal(1, WorkService.EntryDuration(Timer(), Start, Start.AddSeconds(1), null));
        Assert.Equal(1800, WorkService.EntryDuration(Timer(), Start, Start.AddMinutes(30), 1800));
        Assert.Equal(2400, WorkService.EntryDuration(Timer(), Start, Start.AddMinutes(50), 2400));
        // min(span, recorded duration) caps the explicit value.
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start, Start.AddMinutes(30), 1801));
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start, Start.AddMinutes(50), 2401));
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start, Start.AddMinutes(30), 0));
    }

    [Fact]
    public void TimerEntriesCannotMoveOutsideTheirRecordedInterval()
    {
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start.AddSeconds(-1), Start.AddHours(1), null));
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start, Start.AddHours(1).AddSeconds(1), null));
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start.AddMinutes(10), Start.AddMinutes(10), null));
        Assert.Throws<ApiException>(() => WorkService.EntryDuration(Timer(), Start.AddMinutes(10), Start.AddMinutes(70), 60));
    }
}
