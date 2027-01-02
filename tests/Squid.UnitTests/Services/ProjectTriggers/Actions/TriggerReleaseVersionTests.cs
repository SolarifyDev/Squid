using Squid.Core.Services.ProjectTriggers.Actions;

namespace Squid.UnitTests.Services.ProjectTriggers.Actions;

public class TriggerReleaseVersionTests
{
    [Fact]
    public void DefaultPolicy_StartsAtOneAndIncrementsHighestNumericVersion()
    {
        TriggerReleaseVersion.Next([]).ShouldBe("1.0.0");
        TriggerReleaseVersion.Next(["1.9.99", "1.10.12", "1.10.9"]).ShouldBe("1.10.13");
        TriggerReleaseVersion.Next(["1.0", "1.2"]).ShouldBe("1.3");
        TriggerReleaseVersion.Next(["1.0.0", "2.0-beta.1"]).ShouldBe("2.1");
        TriggerReleaseVersion.Next(["1.0.0-alpha.1"]).ShouldBe("1.0.1");
        TriggerReleaseVersion.Next(["2026.1.0.4"]).ShouldBe("2026.1.0.5");
        TriggerReleaseVersion.Next(["custom-tag", "1.0.0"]).ShouldBe("1.0.1");
        TriggerReleaseVersion.Next(["2.0-beta.1", "2.1"]).ShouldBe("2.2");
    }

    [Theory]
    [InlineData("custom-only")]
    [InlineData("v1")]
    [InlineData("1.0.9223372036854775807")]
    public void UnsupportedHistory_ExplainsWhyAutomaticAllocationStopped(string version)
    {
        Should.Throw<TriggerActionRejectedException>(() => TriggerReleaseVersion.Next([version])).Message.ShouldContain("version");
    }

    [Theory]
    [InlineData("{\"deploymentSettings\":{\"hasVersioningStrategy\":true}}")]
    [InlineData("{\"deploymentSettings\":{\"hasVersioningStrategy\":true,\"hasDefaultVersioningStrategy\":false}}")]
    [InlineData("{\"VersioningStrategy\":{\"DonorPackage\":\"package\"}}")]
    [InlineData("{\"DeploymentSettings\":{\"VersioningStrategy\":{\"Template\":\"#{custom}\"}}}")]
    [InlineData("{bad-json")]
    public void UnsupportedOrInvalidProjectStrategy_ExplainsWhyNoVersionWasAllocated(string projectJson)
    {
        Should.Throw<TriggerActionRejectedException>(() => TriggerReleaseVersion.EnsureDefaultPolicy(projectJson)).Message.ShouldContain("versioning");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"deploymentSettings\":{\"hasVersioningStrategy\":false}}")]
    [InlineData("{\"deploymentSettings\":{\"hasVersioningStrategy\":true,\"hasDefaultVersioningStrategy\":true}}")]
    [InlineData("{\"DeploymentSettings\":{\"VersioningStrategy\":{\"Template\":\"#{Octopus.Version.LastMajor}.#{Octopus.Version.LastMinor}.#{Octopus.Version.NextPatch}\"}}}")]
    public void ProjectsWithDefaultOrOctopusNextPatchSettings_UseTheDefaultPolicy(string projectJson)
    {
        Should.NotThrow(() => TriggerReleaseVersion.EnsureDefaultPolicy(projectJson));
    }
}
