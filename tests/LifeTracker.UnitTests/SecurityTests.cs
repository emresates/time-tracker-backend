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
    public void ThrottleKeysAreHashesOfTheNormalizedAddress()
    {
        var key = AccountThrottle.KeyHash("A@EXAMPLE.COM");
        Assert.Matches("^[0-9A-F]{64}$", key);
        Assert.Equal(key, AccountThrottle.KeyHash("A@EXAMPLE.COM"));
        Assert.NotEqual(key, AccountThrottle.KeyHash("B@EXAMPLE.COM"));
        Assert.DoesNotContain("EXAMPLE", key);
    }

    [Fact]
    public void OutboxRetriesBackOffExponentiallyWithinTheResetTokenLifetime()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), EmailDispatcher.Backoff(1));
        Assert.Equal(TimeSpan.FromSeconds(60), EmailDispatcher.Backoff(2));
        Assert.Equal(TimeSpan.FromSeconds(120), EmailDispatcher.Backoff(3));
        var total = Enumerable.Range(1, EmailDispatcher.MaxAttempts - 1).Aggregate(TimeSpan.Zero, (sum, i) => sum + EmailDispatcher.Backoff(i));
        Assert.True(total < TimeSpan.FromMinutes(30));
    }
}
