using System.Linq;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Previewers.Releases;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans.Previewers;

public class CreateReleasePreviewerTests
{
    // A new problem kind without its own code would reach the agent as the generic Rejected.
    [Fact]
    public void EveryProblemKind_HasItsOwnCode()
    {
        var codes = Enum.GetValues<ReleasePreviewProblemKind>().Where(k => k != ReleasePreviewProblemKind.Rejected).Select(CreateReleasePreviewer.CodeOf).ToList();

        codes.ShouldNotContain(PlanIssueCodes.Rejected);
        codes.Distinct().Count().ShouldBe(codes.Count);
        CreateReleasePreviewer.CodeOf(ReleasePreviewProblemKind.Rejected).ShouldBe(PlanIssueCodes.Rejected);
    }

    [Fact]
    public async Task APreview_IsRich_ItsProblemsAreBlockers_AndItsDetailsSayWhatIsStored()
    {
        var release = Release();
        release.Problems.Add(new ReleasePreviewProblemDto { Kind = ReleasePreviewProblemKind.FeedUnreachable, Field = "SelectedPackages[1]", Message = "No version for package api" });
        var preview = new PlanOperationPreviewDto();

        await new CreateReleasePreviewer(Service(release).Object).PreviewAsync(new CreateReleaseCommand(), preview, CancellationToken.None);

        preview.Rich.ShouldNotBeNull();
        preview.Rich.Value.GetProperty("packages").GetArrayLength().ShouldBe(2);
        var blocker = preview.Blockers.ShouldHaveSingleItem();
        (blocker.Code, blocker.Field).ShouldBe((PlanIssueCodes.FeedUnreachable, "SelectedPackages[1]"));
        preview.Details.ShouldBe([
            "Create release 1.4.3 (the next after 1.4.2) of project \"web\" (#10)",
            "Channel \"Default\" (#20), the project's default, lifecycle \"Standard\"",
            "Step \"Deploy web\": package web 2.0.0 from feed \"built-in\" (the latest version in the feed)",
            "Step \"Deploy\" / \"api\": package api no version from feed #7 (feed #7 could not be read)"
        ]);
    }

    [Fact]
    public async Task AMissingProject_IsANotFoundBlocker_AndItsStampSaysRefused()
    {
        var service = new Mock<IReleaseService>();
        service.Setup(x => x.PreviewCreateReleaseAsync(It.IsAny<CreateReleaseCommand>(), It.IsAny<ReleaseDraftOptions>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReleaseProjectNotFoundException(10));
        var previewer = new CreateReleasePreviewer(service.Object);
        var preview = new PlanOperationPreviewDto();

        await previewer.PreviewAsync(new CreateReleaseCommand(), preview, CancellationToken.None);

        (preview.Blockers.ShouldHaveSingleItem().Code, preview.Blockers[0].Field).ShouldBe((PlanIssueCodes.NotFound, "ProjectId"));
        (await previewer.StampAsync(new CreateReleaseCommand(), [], CancellationToken.None)).ShouldStartWith("refused:NotFound:");
    }

    // The stamp holds every version found: one pushed after the preview makes the apply drift instead of storing a version nobody saw.
    [Fact]
    public async Task TheStamp_ChangesWhenAResolvedVersionChanges_AndReusesThePreviewOfTheSameCommand()
    {
        var release = Release();
        var service = Service(release);
        var command = new CreateReleaseCommand();
        var previewer = new CreateReleasePreviewer(service.Object);

        await previewer.PreviewAsync(command, new PlanOperationPreviewDto(), CancellationToken.None);
        var first = await previewer.StampAsync(command, [], CancellationToken.None);

        release.Packages[0].Version = "2.0.1";
        var later = await new CreateReleasePreviewer(service.Object).StampAsync(new CreateReleaseCommand(), [], CancellationToken.None);

        later.ShouldNotBe(first);
        service.Verify(x => x.PreviewCreateReleaseAsync(command, It.IsAny<ReleaseDraftOptions>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // Only what would be stored drifts a plan: a feed's error text or a renamed feed does not.
    [Fact]
    public void TheStamp_HoldsTheChannel_TheVersion_TheProblemKinds_AndEachChosenVersion_Only()
    {
        var release = Release();
        release.Problems.Add(new ReleasePreviewProblemDto { Kind = ReleasePreviewProblemKind.FeedUnreachable, ActionName = "api", Message = "timeout after 30s" });
        var stamp = CreateReleasePreviewer.StampOf(release);

        release.Problems[0].Message = "timeout after 31s";
        release.Packages[0].FeedName = "renamed";
        release.Packages[0].Reason = "other words";

        CreateReleasePreviewer.StampOf(release).ShouldBe(stamp);
        stamp.ShouldBe("channel=20;version=NextAfterLatest:1.4.3;problems=FeedUnreachable:api;packages=Deploy web/=2.0.0,api/=;deferred=False");
    }

    [Theory]
    [InlineData("/channelId", true, false)]
    [InlineData("/version", false, true)]
    [InlineData("/releaseNote", false, false)]
    public void AFieldAnEarlierOperationFills_IsNotDefaulted(string field, bool channel, bool version)
    {
        var options = CreateReleasePreviewer.OptionsOf([new PlanReferenceSite(field, "earlier", "/id")]);

        (options.ChannelFromEarlierOperation, options.VersionFromEarlierOperation).ShouldBe((channel, version));
    }

    [Fact]
    public async Task ThePreview_PassesThePlansReferences_AsOptions()
    {
        var service = Service(Release());
        var preview = new PlanOperationPreviewDto { Deferred = [new PlanIssueDto { Code = PlanIssueCodes.UnresolvedReference, Field = "/channelId" }] };

        await new CreateReleasePreviewer(service.Object).PreviewAsync(new CreateReleaseCommand(), preview, CancellationToken.None);

        service.Verify(x => x.PreviewCreateReleaseAsync(It.IsAny<CreateReleaseCommand>(), It.Is<ReleaseDraftOptions>(o => o.ChannelFromEarlierOperation && !o.VersionFromEarlierOperation), It.IsAny<CancellationToken>()));
    }

    private static Mock<IReleaseService> Service(ReleasePreviewDto release)
    {
        var service = new Mock<IReleaseService>();
        service.Setup(x => x.PreviewCreateReleaseAsync(It.IsAny<CreateReleaseCommand>(), It.IsAny<ReleaseDraftOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => release);
        return service;
    }

    private static ReleasePreviewDto Release() => new()
    {
        ProjectId = 10, ProjectName = "web", ChannelId = 20, ChannelName = "Default", ChannelIsProjectDefault = true, Version = "1.4.3", VersionSource = ReleaseVersionSource.NextAfterLatest, LatestVersion = "1.4.2", LifecycleId = 1, LifecycleName = "Standard",
        Packages =
        [
            new() { StepName = "Deploy web", ActionName = "Deploy web", PackageId = "web", FeedId = 7, FeedName = "built-in", Version = "2.0.0", Source = ReleasePackageVersionSource.LatestInFeed, Reason = "the latest version in the feed" },
            new() { StepName = "Deploy", ActionName = "api", PackageId = "api", FeedId = 7, Version = "", Source = ReleasePackageVersionSource.Unresolved, Reason = "feed #7 could not be read" }
        ]
    };
}
