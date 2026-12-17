using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Deployments.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;

namespace Squid.UnitTests.Services.Deployments.Deployments;

/// <summary>The sentence a deployment of a release that is not the version the caller named is refused with: the facts only, in the release's own project.</summary>
public class ReleaseVersionMismatchTests
{
    [Fact]
    public void WhenTheVersionIsInOneChannel_NamesItsRelease()
    {
        var message = DeploymentPreviewReasons.ReleaseVersionMismatch(1, "Web Shop", "1.0.0", "1.1.0", [new ReleaseOfVersion(2, "Default")]);

        message.ShouldBe("Release 1 of project \"Web Shop\" is version 1.0.0, not 1.1.0; version 1.1.0 is release 2.");
    }

    [Fact]
    public void WhenTheVersionIsInSeveralChannels_ListsEachReleaseWithItsChannel()
    {
        var message = DeploymentPreviewReasons.ReleaseVersionMismatch(1, "Web Shop", "1.0.0", "1.1.0", [new ReleaseOfVersion(2, "Default"), new ReleaseOfVersion(5, "Beta")]);

        message.ShouldBe("Release 1 of project \"Web Shop\" is version 1.0.0, not 1.1.0; version 1.1.0 is release 2 (channel \"Default\"), release 5 (channel \"Beta\").");
    }

    [Fact]
    public void WhenTheProjectHasNoSuchVersion_SaysSo()
    {
        var message = DeploymentPreviewReasons.ReleaseVersionMismatch(1, "Web Shop", "1.0.0", "1.1.0", []);

        message.ShouldBe("Release 1 of project \"Web Shop\" is version 1.0.0, not 1.1.0; the project has no release of version 1.1.0.");
    }

    [Fact]
    public void TheVersionAsked_IsShownTrimmed_AndEveryValueIsCleaned()
    {
        var message = DeploymentPreviewReasons.ReleaseVersionMismatch(1, "Web\nShop", "1.0.0", "  1.1.0 ", []);

        message.ShouldBe("Release 1 of project \"Web\\u000AShop\" is version 1.0.0, not 1.1.0; the project has no release of version 1.1.0.");
    }

    [Fact]
    public void TheException_IsADeploymentValidationFailure_CarryingTheReleaseAndTheVersionAsked()
    {
        var exception = new ReleaseVersionMismatchException(1, "1.1.0", "message");

        exception.ShouldBeAssignableTo<DeploymentValidationException>();
        (exception.ReleaseId, exception.RequestedVersion, exception.Message).ShouldBe((1, "1.1.0", "message"));
    }
}
