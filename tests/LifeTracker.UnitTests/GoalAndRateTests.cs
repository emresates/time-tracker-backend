using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using LifeTracker.Api.Validators;
using Xunit;

namespace LifeTracker.UnitTests;

public sealed class GoalAndRateTests
{
    private static readonly GoalInput Daily = new("  Read  ", GoalPeriod.Daily, 30);

    [Fact]
    public void GoalTitleIsTrimmedAndBounded()
    {
        Assert.Equal("Read", WorkService.ValidateGoal(Daily));
        Assert.Equal(new string('x', 80), WorkService.ValidateGoal(Daily with { Title = new string('x', 80) + " " }));
        Assert.Throws<ApiException>(() => WorkService.ValidateGoal(Daily with { Title = "   " }));
        Assert.Throws<ApiException>(() => WorkService.ValidateGoal(Daily with { Title = null! }));
        Assert.Throws<ApiException>(() => WorkService.ValidateGoal(Daily with { Title = new string('x', 81) }));
    }

    [Theory]
    [InlineData(GoalPeriod.Daily, 1, true)]
    [InlineData(GoalPeriod.Daily, 1440, true)]
    [InlineData(GoalPeriod.Daily, 1441, false)]
    [InlineData(GoalPeriod.Daily, 0, false)]
    [InlineData(GoalPeriod.Weekly, 10_080, true)]
    [InlineData(GoalPeriod.Weekly, 10_081, false)]
    [InlineData(GoalPeriod.Weekly, -5, false)]
    [InlineData((GoalPeriod)7, 30, false)]
    public void GoalTargetDependsOnThePeriod(GoalPeriod period, int minutes, bool valid)
    {
        var input = Daily with { Period = period, TargetMinutes = minutes };
        if (valid)
            WorkService.ValidateGoal(input);
        else
            Assert.Equal("validation_error", Assert.Throws<ApiException>(() => WorkService.ValidateGoal(input)).Code);
    }

    [Fact]
    public void GoalLinksAtMostOneTargetAndLimitsColor()
    {
        WorkService.ValidateGoal(Daily with { CategoryId = Guid.NewGuid() });
        WorkService.ValidateGoal(Daily with { ProjectId = Guid.NewGuid(), Color = new string('x', 20) });
        Assert.Throws<ApiException>(() => WorkService.ValidateGoal(Daily with { CategoryId = Guid.NewGuid(), ProjectId = Guid.NewGuid() }));
        Assert.Throws<ApiException>(() => WorkService.ValidateGoal(Daily with { Color = new string('x', 21) }));
        // Sync payloads get the same attribute rules as REST bodies.
        RecordValidator.ThrowIfInvalid(Daily);
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(Daily with { Title = new string('x', 81) }));
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(Daily with { TargetMinutes = 10_081 }));
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(Daily with { Color = new string('x', 21) }));
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, "EUR", true)]
    [InlineData("0", "USD", true)]
    [InlineData("12.5", "TRY", true)]
    [InlineData("12.50", "TRY", true)]
    [InlineData("1000000", "USD", true)]
    [InlineData("1000000.01", "USD", false)]
    [InlineData("-0.01", "USD", false)]
    [InlineData("12.345", "USD", false)]
    [InlineData("10", null, false)]
    [InlineData("10", "usd", false)]
    [InlineData("10", "US", false)]
    [InlineData("10", "USDT", false)]
    [InlineData("10", "ÜSD", false)]
    [InlineData(null, "U1D", false)]
    public void HourlyRateNeedsTwoDecimalsAndAnIsoCurrency(string? rate, string? currency, bool valid)
    {
        decimal? value = rate is null ? null : decimal.Parse(rate, System.Globalization.CultureInfo.InvariantCulture);
        if (valid)
            WorkService.ValidateRate(value, currency);
        else
            Assert.Equal("validation_error", Assert.Throws<ApiException>(() => WorkService.ValidateRate(value, currency)).Code);
    }

    [Fact]
    public void ProjectCurrencyAttributeMatchesTheServiceRule()
    {
        RecordValidator.ThrowIfInvalid(new ProjectInput("P", HourlyRate: 10m, Currency: "USD"));
        RecordValidator.ThrowIfInvalid(new ProjectInput("P"));
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(new ProjectInput("P", HourlyRate: 10m, Currency: "usd")));
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(new ProjectInput("P", Currency: "EURO")));
    }
}
