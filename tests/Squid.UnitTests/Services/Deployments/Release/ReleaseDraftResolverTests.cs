using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.Deployments.Release;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.UnitTests.Services.Deployments.ReleaseServices;

/// <summary>What a release request leaves out, worked out by the server; a selection the request makes always wins.</summary>
public class ReleaseDraftResolverTests
{
    private const int ProjectId = 10;
    private const int DefaultChannelId = 20;
    private const int FeedId = 7;

    private readonly Mock<IProjectDataProvider> _projects = new();
    private readonly Mock<IChannelDataProvider> _channels = new();
    private readonly Mock<IReleaseDataProvider> _releases = new();
    private readonly Mock<IDeploymentPackageReferenceService> _references = new();
    private readonly Mock<IExternalFeedPackageVersionService> _feeds = new();
    private readonly Mock<IChannelVersionRuleDataProvider> _ruleData = new();
    private readonly Mock<IRepository> _repository = new();

    private readonly List<PackageReferenceDto> _refs = [];
    private readonly List<ChannelVersionRule> _rules = [];

    public ReleaseDraftResolverTests()
    {
        _projects.Setup(x => x.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>())).ReturnsAsync(new Project { Id = ProjectId, Name = "web", SpaceId = 1 });
        _channels.Setup(x => x.GetDefaultChannelByProjectIdAsync(ProjectId, It.IsAny<CancellationToken>())).ReturnsAsync(new Channel { Id = DefaultChannelId, Name = "Default", ProjectId = ProjectId, SpaceId = 1, IsDefault = true });
        _references.Setup(x => x.GetPackageReferencesAsync(ProjectId, It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_refs);
        _ruleData.Setup(x => x.GetRulesByChannelIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(_rules);
        _repository.Setup(x => x.QueryNoTracking<ExternalFeed>(null)).Returns(Array.Empty<ExternalFeed>().BuildMock());
        LatestRelease(null);
    }

    private ReleaseDraftResolver Sut() => new(_projects.Object, _channels.Object, _releases.Object, _references.Object, _feeds.Object, _ruleData.Object, new ChannelVersionRuleValidator(), _repository.Object);

    // ── Channel and version ─────────────────────────────────────────────────

    [Fact]
    public async Task NoChannel_IsTheProjectsDefault()
    {
        var draft = await Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId, Version = "1.0.0" }, null, CancellationToken.None);

        draft.Preview.ChannelId.ShouldBe(DefaultChannelId);
        draft.Preview.ChannelIsProjectDefault.ShouldBeTrue();
        draft.Channel.Id.ShouldBe(DefaultChannelId);
    }

    [Fact]
    public async Task NoChannel_AndNoDefault_IsRefused()
    {
        _channels.Setup(x => x.GetDefaultChannelByProjectIdAsync(ProjectId, It.IsAny<CancellationToken>())).ReturnsAsync((Channel)null);

        await Should.ThrowAsync<ReleaseDefaultChannelNotFoundException>(() => Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId, Version = "1.0.0" }, null, CancellationToken.None));
    }

    [Fact]
    public async Task AGivenChannel_IsUsed_AndNotTheDefault()
    {
        _channels.Setup(x => x.GetChannelByIdAsync(21, It.IsAny<CancellationToken>())).ReturnsAsync(new Channel { Id = 21, Name = "Hotfix", ProjectId = ProjectId, SpaceId = 1 });

        var draft = await Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId, ChannelId = 21, Version = "1.0.0" }, null, CancellationToken.None);

        draft.Preview.ChannelId.ShouldBe(21);
        draft.Preview.ChannelIsProjectDefault.ShouldBeFalse();
        _channels.Verify(x => x.GetDefaultChannelByProjectIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("2.3.4", null, "2.3.4", ReleaseVersionSource.Given)]
    [InlineData(null, "1.4.9", "1.4.10", ReleaseVersionSource.NextAfterLatest)]
    [InlineData("  ", "1.0-beta", "1.1", ReleaseVersionSource.NextAfterLatest)]
    [InlineData(null, null, "", ReleaseVersionSource.Missing)]
    [InlineData(null, "release-a", "", ReleaseVersionSource.Missing)]
    public async Task TheVersion_IsGiven_OrTheNextAfterTheChannelsLatest(string given, string latest, string expected, ReleaseVersionSource source)
    {
        LatestRelease(latest);

        var draft = await Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId, Version = given }, null, CancellationToken.None);

        draft.Preview.Version.ShouldBe(expected);
        draft.Preview.VersionSource.ShouldBe(source);
        draft.Preview.Problems.Select(p => p.Kind).ShouldBe(source == ReleaseVersionSource.Missing ? [ReleasePreviewProblemKind.VersionRequired] : []);
    }

    // A placeholder of a plan reference is not a value: no default is worked out from it, and what depends on it waits for the apply.
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AChannelOrVersionFromAnEarlierOperation_IsNotDefaulted(bool channelRef, bool versionRef)
    {
        Reference("Deploy web", "web");
        FeedHolds("web", "1.0.0");

        var draft = await Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId }, new ReleaseDraftOptions { ChannelFromEarlierOperation = channelRef, VersionFromEarlierOperation = versionRef }, CancellationToken.None);

        draft.Preview.VersionSource.ShouldBe(ReleaseVersionSource.FromEarlierOperation);
        draft.Preview.ChannelFromEarlierOperation.ShouldBe(channelRef);
        draft.Preview.PackagesFromEarlierOperation.ShouldBe(channelRef);
        draft.Preview.Problems.ShouldBeEmpty();
        _channels.Verify(x => x.GetDefaultChannelByProjectIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), channelRef ? Times.Never() : Times.Once());
        _releases.Verify(x => x.GetReleasesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Packages ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFeedFromAnotherSpaceIsRejectedBeforeListingVersions(bool selected)
    {
        _repository.Setup(x => x.QueryNoTracking<ExternalFeed>(null))
            .Returns(new[] { new ExternalFeed { Id = FeedId, SpaceId = 2 } }.BuildMock());
        var command = new CreateReleaseCommand { ProjectId = ProjectId, Version = "1.0.0" };
        if (selected)
            command.SelectedPackages = [new() { FeedId = FeedId, ActionName = "Run", PackageReferenceName = "scripts", Version = "1.0.0" }];
        else
            Reference("Run", "scripts");

        await Should.ThrowAsync<DeploymentValidationException>(() => Sut().ResolveAsync(command, null, CancellationToken.None));

        _feeds.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task APackageStepWithoutSelection_GetsTheLatestReleasedVersionInItsFeed()
    {
        Reference("Deploy web", "web");
        FeedHolds("web", "1.2.0", "1.10.0", "1.11.0-beta");

        var package = (await ResolveAsync()).Packages.ShouldHaveSingleItem();

        package.Version.ShouldBe("1.10.0", "a pre-release is left out unless a channel rule names a pre-release tag");
        package.Source.ShouldBe(ReleasePackageVersionSource.LatestInFeed);
        package.Reason.ShouldBe("the latest version in the feed");
    }

    [Fact]
    public async Task APreRelease_IsChosen_WhenAChannelRuleNamesAPreReleaseTagForTheStep()
    {
        Reference("Deploy web", "web");
        FeedHolds("web", "1.10.0", "1.11.0-beta.2", "1.11.0-rc.1");
        _rules.Add(new ChannelVersionRule { ActionNames = "Deploy web", PreReleaseTag = "^beta" });

        (await ResolveAsync()).Packages.ShouldHaveSingleItem().Version.ShouldBe("1.11.0-beta.2");
    }

    [Fact]
    public async Task TheLatestVersion_IsTheLatestTheChannelsRulesAllow()
    {
        Reference("Deploy web", "web");
        FeedHolds("web", "2.0.0", "1.5.0", "1.4.0");
        _rules.Add(new ChannelVersionRule { VersionRange = "[1.0,2.0)" });

        var package = (await ResolveAsync()).Packages.ShouldHaveSingleItem();

        package.Version.ShouldBe("1.5.0");
        package.Reason.ShouldContain("the latest is 2.0.0");
    }

    [Fact]
    public async Task ATagThatIsNotAVersion_IsNeverChosen()
    {
        Reference("Deploy web", "web");
        FeedHolds("web", "latest", "main", "1.0.0");

        (await ResolveAsync()).Packages.ShouldHaveSingleItem().Version.ShouldBe("1.0.0");
    }

    [Fact]
    public async Task OnlyTagsThatAreNotVersions_ArePackageVersionNotFound()
    {
        Reference("Deploy web", "web");
        FeedHolds("web", "latest", "stable");

        var problem = (await ResolveAsync()).Problems.ShouldHaveSingleItem();

        problem.Kind.ShouldBe(ReleasePreviewProblemKind.PackageVersionNotFound);
        problem.Message.ShouldContain("no versioned tags");
    }

    [Fact]
    public async Task AStepThatNamesItsOwnVersion_KeepsIt_WithoutReadingTheFeed()
    {
        Reference("Deploy web", "web", defaultVersion: "3.1.0");

        var package = (await ResolveAsync()).Packages.ShouldHaveSingleItem();

        package.Version.ShouldBe("3.1.0");
        package.Source.ShouldBe(ReleasePackageVersionSource.StepDefault);
        _feeds.VerifyNoOtherCalls();
    }

    // A variable expression is evaluated when the step deploys: no literal "#{…}" is stored, and no selection at all, as before.
    [Fact]
    public async Task AStepVersionThatIsAnExpression_StoresNoSelection()
    {
        Reference("Deploy web", "web", defaultVersion: "#{AppVersion}");

        var preview = await ResolveAsync();

        preview.Packages.ShouldHaveSingleItem().Source.ShouldBe(ReleasePackageVersionSource.AtDeployment);
        preview.Problems.ShouldBeEmpty();
        ReleaseDraftResolver.Complete(new CreateReleaseCommand(), preview).SelectedPackages.ShouldBeEmpty();
        _feeds.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ADisabledStep_AndAStepOutsideOnlyActions_AreLeftAlone()
    {
        Reference("Deploy web", "web");
        Reference("Deploy old", "old", disabled: true);
        Reference("A person's step", "theirs");
        FeedHolds("web", "1.0.0");

        var draft = await Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId, Version = "1.0.0" }, new ReleaseDraftOptions { OnlyActions = ["deploy WEB"] }, CancellationToken.None);

        draft.Preview.Packages.ShouldHaveSingleItem().ActionName.ShouldBe("Deploy web");
        draft.Preview.Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task ASelection_Wins_OverTheStepsVersion_AndTheFeed_AndTheOthersAreFilled()
    {
        Reference("Deploy web", "web", defaultVersion: "3.1.0");
        Reference("Deploy api", "api");
        FeedHolds("api", "4.0.0");

        var preview = await ResolveAsync(new CreateReleaseSelectedPackageDto { ActionName = "deploy WEB", PackageReferenceName = "web", FeedId = FeedId, Version = "0.9.0" });

        preview.Packages.Select(p => (p.ActionName, p.Version, p.Source)).ShouldBe([("deploy WEB", "0.9.0", ReleasePackageVersionSource.Selected), ("Deploy api", "4.0.0", ReleasePackageVersionSource.LatestInFeed)]);
        preview.Problems.ShouldBeEmpty();
    }

    [Fact]
    public async Task ReferencesWithTheSameActionAndPackageName_UseTheirOwnFeedSelections()
    {
        Reference("Shared", "scripts");
        Reference("Shared", "scripts");
        _refs[1].FeedId = FeedId + 1;

        var preview = await ResolveAsync(
            new CreateReleaseSelectedPackageDto { ActionName = "Shared", PackageReferenceName = "scripts", FeedId = FeedId, Version = "1.0.0" },
            new CreateReleaseSelectedPackageDto { ActionName = "Shared", PackageReferenceName = "scripts", FeedId = FeedId + 1, Version = "2.0.0" });

        preview.Packages.Select(p => (p.FeedId, p.Version)).ShouldBe([(FeedId, "1.0.0"), (FeedId + 1, "2.0.0")]);
        _feeds.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AnEmptyFeed_IsPackageVersionNotFound_NamingTheStep()
    {
        Reference("Deploy web", "web");
        FeedHolds("web");

        var problem = (await ResolveAsync()).Problems.ShouldHaveSingleItem();

        (problem.Kind, problem.Field, problem.ActionName).ShouldBe((ReleasePreviewProblemKind.PackageVersionNotFound, "SelectedPackages", "Deploy web"));
        problem.Message.ShouldContain("holds no version");
    }

    // An HTTP error, even after some pages were read, is no list to take the latest from; nor is a thrown network error.
    [Theory]
    [InlineData("HTTP 401 Unauthorized", false)]
    [InlineData("HTTP 500 Internal Server Error", true)]
    [InlineData(null, false)]
    public async Task AFeedThatCouldNotBeRead_IsFeedUnreachable_WithTheReason(string failure, bool partial)
    {
        Reference("Deploy web", "web");

        if (failure == null) _feeds.Setup(x => x.ReadAllVersionsAsync(FeedId, "web", It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("connection refused"));
        else _feeds.Setup(x => x.ReadAllVersionsAsync(FeedId, "web", It.IsAny<CancellationToken>())).ReturnsAsync(FeedVersionListing.Failed(partial ? ["1.0.0"] : [], failure));

        var preview = await ResolveAsync();

        preview.Packages.ShouldHaveSingleItem().Source.ShouldBe(ReleasePackageVersionSource.Unresolved);
        var problem = preview.Problems.ShouldHaveSingleItem();
        problem.Kind.ShouldBe(ReleasePreviewProblemKind.FeedUnreachable);
        problem.Message.ShouldContain(failure ?? "connection refused");
    }

    [Fact]
    public async Task NoVersionTheRulesAllow_IsPackageVersionNotFound()
    {
        Reference("Deploy web", "web");
        FeedHolds("web", "2.0.0");
        _rules.Add(new ChannelVersionRule { VersionRange = "[1.0,2.0)" });

        var problem = (await ResolveAsync()).Problems.ShouldHaveSingleItem();

        problem.Kind.ShouldBe(ReleasePreviewProblemKind.PackageVersionNotFound);
        problem.Message.ShouldContain("is allowed");
    }

    // A full selection (what the release form sends) reads no feed and no rule: it stores what it always stored.
    [Fact]
    public async Task AFullSelection_ReadsNoFeed_AndNoRules()
    {
        Reference("Deploy web", "web");

        await ResolveAsync(new CreateReleaseSelectedPackageDto { ActionName = "Deploy web", PackageReferenceName = "web", FeedId = FeedId, Version = "1.0.0" });

        _feeds.VerifyNoOtherCalls();
        _ruleData.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AHistoricalImport_KeepsExactlyWhatItSends()
    {
        Reference("Deploy web", "web");
        var selection = new CreateReleaseSelectedPackageDto { ActionName = "Other", PackageReferenceName = "x", FeedId = 3, Version = "1" };

        var draft = await Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId, IsHistoricalImport = true, Version = "2", SelectedPackages = [selection] }, null, CancellationToken.None);

        draft.Preview.Packages.ShouldHaveSingleItem().ActionName.ShouldBe("Other");
        draft.Preview.VersionSource.ShouldBe(ReleaseVersionSource.Given);
        _references.VerifyNoOtherCalls();
    }

    // ── Complete ────────────────────────────────────────────────────────────

    [Fact]
    public void Complete_KeepsTheSelectionsAsSent_ThenAddsTheWorkedOutOnes_AndLeavesTheRequestAsItWas()
    {
        var sent = new CreateReleaseSelectedPackageDto { ActionName = "a", PackageReferenceName = "p", FeedId = 1, Version = "1" };
        var command = new CreateReleaseCommand { ProjectId = ProjectId, SelectedPackages = [sent] };
        var preview = new ReleasePreviewDto { ChannelId = 5, Version = "2.0", Packages = [Entry("a", ReleasePackageVersionSource.Selected), Entry("b", ReleasePackageVersionSource.LatestInFeed), Entry("c", ReleasePackageVersionSource.StepDefault), Entry("d", ReleasePackageVersionSource.Unresolved), Entry("e", ReleasePackageVersionSource.AtDeployment)] };

        var completed = ReleaseDraftResolver.Complete(command, preview);

        completed.SelectedPackages.Select(p => p.ActionName).ShouldBe(["a", "b", "c"]);
        completed.SelectedPackages[0].ShouldBeSameAs(sent);
        (completed.ChannelId, completed.Version).ShouldBe((5, "2.0"));
        (command.ChannelId, command.Version, command.SelectedPackages.Count).ShouldBe((0, null, 1));
    }

    // A property added to the command later must be carried by Complete, or creating a release would silently drop it.
    [Fact]
    public void Complete_CarriesEveryPropertyOfTheRequest()
    {
        var command = new CreateReleaseCommand { SpaceId = 3, ProjectId = 4, ReleaseNote = "n", IgnoreChannelRules = true, HistoricalCreatedDate = DateTimeOffset.UnixEpoch, IsHistoricalImport = true, HistoricalSnapshots = new HistoricalReleaseSnapshots(1, 2) };
        var preview = new ReleasePreviewDto { ChannelId = 5, Version = "6" };

        var completed = ReleaseDraftResolver.Complete(command, preview);

        foreach (var property in typeof(CreateReleaseCommand).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.Name is not nameof(CreateReleaseCommand.ChannelId) and not nameof(CreateReleaseCommand.Version) and not nameof(CreateReleaseCommand.SelectedPackages)))
        {
            property.GetValue(command).ShouldNotBe(property.PropertyType.IsValueType ? Activator.CreateInstance(property.PropertyType) : null, $"set {property.Name} in this test");
            property.GetValue(completed).ShouldBe(property.GetValue(command), $"Complete drops {property.Name}");
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private async Task<ReleasePreviewDto> ResolveAsync(params CreateReleaseSelectedPackageDto[] selections) => (await Sut().ResolveAsync(new CreateReleaseCommand { ProjectId = ProjectId, Version = "1.0.0", SelectedPackages = selections.ToList() }, null, CancellationToken.None)).Preview;

    private void Reference(string action, string packageId, string defaultVersion = null, bool disabled = false) => _refs.Add(new PackageReferenceDto { ActionName = action, StepName = action, PackageReferenceName = packageId, PackageId = packageId, FeedId = FeedId, FeedName = "built-in", DefaultVersion = defaultVersion, StepIsDisabled = disabled });

    // As the feed service answers: highest first, what is not a version last.
    private void FeedHolds(string packageId, params string[] versions) => _feeds.Setup(x => x.ReadAllVersionsAsync(FeedId, packageId, It.IsAny<CancellationToken>())).ReturnsAsync(FeedVersionListing.Of(PackageVersionFilter.SortByVersionDescending(versions)));

    private void LatestRelease(string version) => _releases.Setup(x => x.GetReleasesAsync(1, 1, ProjectId, It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync((version == null ? 0 : 1, version == null ? new List<ReleaseEntity>() : [new ReleaseEntity { Version = version }]));

    private static ReleasePreviewPackageDto Entry(string action, ReleasePackageVersionSource source) => new() { ActionName = action, Source = source, Version = source is ReleasePackageVersionSource.Unresolved or ReleasePackageVersionSource.AtDeployment ? "" : "1" };
}
