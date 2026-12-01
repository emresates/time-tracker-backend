using System.Net;
using LifeTracker.Api.Authentication;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Validators;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LifeTracker.UnitTests;

public sealed class SecurityTests
{
    [Fact]
    public void RecordValidatorReadsPrimaryConstructorAttributesAndNestedInputs()
    {
        RecordValidator.ThrowIfInvalid(new CategoryInput("Focus"));
        Assert.Equal("validation_error", Assert.Throws<ApiException>(() =>
            RecordValidator.ThrowIfInvalid(new CategoryInput(new string('x', 121)))).Code);
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(new CategoryInput(null!)));
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(new ProjectInput("P", EstimatedDurationSeconds: -1)));
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(new TimeEntryInput(default, default, null!)));
        var nested = Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(
            new TimeEntryInput(default, default, new ActivityInput(Description: new string('x', 4001)))));
        Assert.Contains("Activity.Description", nested.Message);
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(
            new DayTemplateInput("Day", [new DayTemplateBlockInput(new string('x', 121), 0, 30)])));
        Assert.Throws<ApiException>(() => RecordValidator.ThrowIfInvalid(
            new DayTemplateInput("Day", [null!])));
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:aaaa:bbbb:cccc:dddd", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2::/64")]
    public void IpPartitionsGroupIpv6ByPrefix(string address, string partition)
    {
        Assert.Equal(partition, ClientAddress.Partition(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", true, true)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", true, false)]
    [InlineData("changeme-changeme-0123456789abcdefghijklmnop", true, false)]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", false, true)]
    public void ProductionRejectsLowEntropySigningKeys(string key, bool production, bool accepted)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "issuer", ["Jwt:Audience"] = "audience", ["Jwt:SigningKey"] = key
        }).Build();
        if (accepted)
            Assert.NotNull(JwtSettings.Read(config, production));
        else
            Assert.Throws<InvalidOperationException>(() => JwtSettings.Read(config, production));
    }

    [Fact]
    public void FailedLoginsLockTheAddressUntilTheLockoutEnds()
    {
        var clock = new ManualClock();
        var throttle = new AccountThrottle(clock);
        for (var i = 0; i < AccountThrottle.MaxFailedLogins; i++)
        {
            throttle.Acquire(AccountAction.Login, "A@EXAMPLE.COM");
            throttle.LoginFailed("A@EXAMPLE.COM");
        }
        Assert.Equal(429, Assert.Throws<ApiException>(() => throttle.Acquire(AccountAction.Login, "A@EXAMPLE.COM")).Status);
        throttle.Acquire(AccountAction.Login, "B@EXAMPLE.COM");
        clock.Now += AccountThrottle.Lockout;
        throttle.Acquire(AccountAction.Login, "A@EXAMPLE.COM");

        for (var i = 0; i < AccountThrottle.MaxFailedLogins - 1; i++)
            throttle.LoginFailed("A@EXAMPLE.COM");
        throttle.LoginSucceeded("A@EXAMPLE.COM");
        throttle.LoginFailed("A@EXAMPLE.COM");
        throttle.Acquire(AccountAction.Login, "A@EXAMPLE.COM");
    }

    [Fact]
    public void EmailRequestsAreLimitedPerAddressAndAction()
    {
        var clock = new ManualClock();
        var throttle = new AccountThrottle(clock);
        for (var i = 0; i < AccountThrottle.MaxRequests; i++)
            throttle.Acquire(AccountAction.ResetPassword, "A@EXAMPLE.COM");
        Assert.Throws<ApiException>(() => throttle.Acquire(AccountAction.ResetPassword, "A@EXAMPLE.COM"));
        throttle.Acquire(AccountAction.VerifyEmail, "A@EXAMPLE.COM");
        clock.Now += AccountThrottle.Window;
        throttle.Acquire(AccountAction.ResetPassword, "A@EXAMPLE.COM");
    }

    private sealed class ManualClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
