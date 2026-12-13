using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class UpdateVersionTests
{
    [Theory]
    [InlineData("0.261206.42", 261206, 42)]
    [InlineData("v0.261206.42", 261206, 42)]
    [InlineData("V0.261206.42", 261206, 42)]
    [InlineData("0.261206", 261206, 0)]
    [InlineData("0.261206.0", 261206, 0)]
    public void TryParse_AcceptsReleaseTags(string value, int date, int build)
    {
        Assert.True(ReleaseVersion.TryParse(value, out var version));
        Assert.Equal(date, version.Date);
        Assert.Equal(build, version.Build);
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.261206.42")]
    [InlineData("0.2612.42")]
    [InlineData("0.261301.42")]
    [InlineData("0.261206.-1")]
    [InlineData("0.261206.4.2")]
    [InlineData("0.0.0-dev")]
    public void TryParse_RejectsInvalidValues(string value)
    {
        Assert.False(ReleaseVersion.TryParse(value, out _));
    }

    [Fact]
    public void Compare_OrdersByDateThenBuild()
    {
        Assert.True(ReleaseVersion.TryParse("0.261207.1", out var nextDay));
        Assert.True(ReleaseVersion.TryParse("0.261206.99", out var previousDay));
        Assert.True(ReleaseVersion.TryParse("0.261206.42", out var earlierBuild));
        Assert.True(ReleaseVersion.TryParse("0.261206.42", out var sameBuild));

        Assert.True(nextDay.CompareTo(previousDay) > 0);
        Assert.True(earlierBuild.CompareTo(sameBuild) == 0);
        Assert.Equal("0.261206.42", earlierBuild.ToString());
    }
}
