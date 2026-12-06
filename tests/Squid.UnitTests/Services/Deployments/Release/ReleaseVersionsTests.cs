using Squid.Core.Services.Deployments.Release;

namespace Squid.UnitTests.Services.Deployments.ReleaseServices;

/// <summary>The next version the release form suggests (SquidWeb ReleasesCreate.tsx nextVersionFromLatest), case for case.</summary>
public class ReleaseVersionsTests
{
    [Theory]
    [InlineData("1.4.2", "1.4.3")]
    [InlineData("1.9", "1.10")]
    [InlineData("2.0.0.7", "2.0.0.8")]
    [InlineData("2.0-beta.1", "2.1")]
    [InlineData("1.007", "1.8")]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("7", null)]
    [InlineData("v1.2", null)]
    [InlineData("1.0+abc", null)]
    [InlineData("1..2", null)]
    [InlineData("release", null)]
    public void NextAfter_RaisesTheLastNumber_OfPlainNumbers(string latest, string expected)
    {
        ReleaseVersions.NextAfter(latest).ShouldBe(expected);
    }
}
