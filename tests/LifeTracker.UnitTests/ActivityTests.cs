using LifeTracker.Api.Authentication;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Services;
using LifeTracker.Api.Validators;
using Xunit;

namespace LifeTracker.UnitTests;

public sealed class ActivityTests
{
    [Fact]
    public void MissingTagsAreAllowed()
    {
        Assert.True(new ActivityValidator().Validate(new ActivityInput()).IsValid);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void BlankTagsAreRejected(string? tag)
    {
        Assert.False(new ActivityValidator().Validate(new ActivityInput(Tags: [tag!])).IsValid);
    }

    [Fact]
    public void ExcessTagsAreRejected()
    {
        var tags = Enumerable.Range(1, 31).Select(x => x.ToString()).ToArray();
        Assert.False(new ActivityValidator().Validate(new ActivityInput(Tags: tags)).IsValid);
    }

    [Fact]
    public void TimestampNormalizationPreservesUtcInstantAtPostgresPrecision()
    {
        var input = new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(3)).AddTicks(129);
        var result = WorkService.PostgresInstant(input);
        Assert.Equal(TimeSpan.Zero, result.Offset);
        Assert.Equal(6, result.Hour);
        Assert.Equal(input.UtcTicks - 9, result.UtcTicks);
    }

    [Fact]
    public void RefreshSecretsAreUrlSafeAndHashDeterministically()
    {
        var first = TokenIssuer.NewSecret();
        var second = TokenIssuer.NewSecret();
        Assert.Matches("^[a-zA-Z0-9_-]{43}$", first);
        Assert.NotEqual(first, second);
        Assert.Matches("^[A-F0-9]{64}$", TokenIssuer.Hash(first));
        Assert.NotEqual(TokenIssuer.Hash(first), TokenIssuer.Hash(second));
    }
}
