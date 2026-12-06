using Squid.Core.Validators.Deployments.Release;
using Squid.Message.Commands.Deployments.Release;

namespace Squid.UnitTests.Validators.Deployments.Releases;

public class CreateReleaseCommandValidatorTests
{
    private readonly CreateReleaseCommandValidator _validator = new();

    [Fact]
    public void Valid_Command_Passes()
    {
        var command = new CreateReleaseCommand
        {
            Version = "1.0.0",
            ProjectId = 1,
            ChannelId = 1
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeTrue();
    }

    // The server works out a missing version (the next after the channel's latest release) and a missing channel (the project's default).
    [Theory]
    [InlineData(null, 1)]
    [InlineData("", 1)]
    [InlineData("   ", 1)]
    [InlineData("1.0.0", 0)]
    [InlineData(null, 0)]
    public void Missing_Version_Or_Channel_Passes(string version, int channelId)
    {
        var command = new CreateReleaseCommand { Version = version, ProjectId = 1, ChannelId = channelId };

        _validator.Validate(command).IsValid.ShouldBeTrue();
    }

    // A historical import names the version Octopus gave it; it is never worked out.
    [Fact]
    public void AHistoricalImport_StillRequiresAVersion()
    {
        _validator.Validate(new CreateReleaseCommand { ProjectId = 1, ChannelId = 1, IsHistoricalImport = true }).Errors.ShouldContain(e => e.PropertyName == "Version");
    }

    [Fact]
    public void TooLong_Version_Fails()
    {
        var command = new CreateReleaseCommand { Version = new string('1', 350), ProjectId = 1 };

        _validator.Validate(command).Errors.ShouldContain(e => e.PropertyName == "Version");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Invalid_ProjectId_Fails(int projectId)
    {
        var command = new CreateReleaseCommand
        {
            Version = "1.0.0",
            ProjectId = projectId,
            ChannelId = 1
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "ProjectId");
    }

    [Theory]
    [InlineData(-1)]
    public void Invalid_ChannelId_Fails(int channelId)
    {
        var command = new CreateReleaseCommand
        {
            Version = "1.0.0",
            ProjectId = 1,
            ChannelId = channelId
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName == "ChannelId");
    }

    [Fact]
    public void SelectedPackage_WithEmptyActionName_Fails()
    {
        var command = new CreateReleaseCommand
        {
            Version = "1.0.0",
            ProjectId = 1,
            ChannelId = 1,
            SelectedPackages =
            [
                new CreateReleaseSelectedPackageDto
                {
                    ActionName = "",
                    Version = "1.2.3"
                }
            ]
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName.Contains("ActionName"));
    }

    [Fact]
    public void SelectedPackage_WithEmptyVersion_Fails()
    {
        var command = new CreateReleaseCommand
        {
            Version = "1.0.0",
            ProjectId = 1,
            ChannelId = 1,
            SelectedPackages =
            [
                new CreateReleaseSelectedPackageDto
                {
                    ActionName = "Deploy web",
                    Version = ""
                }
            ]
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName.Contains("Version"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void SelectedPackage_WithInvalidFeedId_Fails(int feedId)
    {
        var command = new CreateReleaseCommand
        {
            Version = "1.0.0",
            ProjectId = 1,
            ChannelId = 1,
            SelectedPackages =
            [
                new CreateReleaseSelectedPackageDto
                {
                    ActionName = "Deploy a Package",
                    PackageReferenceName = "Newtonsoft.Json",
                    Version = "13.0.3",
                    FeedId = feedId
                }
            ]
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeFalse();
        result.Errors.ShouldContain(e => e.PropertyName.Contains("FeedId"));
    }

    [Fact]
    public void SelectedPackage_WithPositiveFeedId_Passes()
    {
        var command = new CreateReleaseCommand
        {
            Version = "1.0.0",
            ProjectId = 1,
            ChannelId = 1,
            SelectedPackages =
            [
                new CreateReleaseSelectedPackageDto
                {
                    ActionName = "Deploy a Package",
                    PackageReferenceName = "Newtonsoft.Json",
                    Version = "13.0.3",
                    FeedId = 1
                }
            ]
        };

        var result = _validator.Validate(command);

        result.IsValid.ShouldBeTrue();
    }
}
