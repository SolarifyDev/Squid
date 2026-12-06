using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Requests.Deployments.Release;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Deployments.Releases;

/// <summary>
/// A release request that leaves its channel, version or package versions out, on a real Postgres database: the project's default channel, the next
/// version after the channel's latest release, and each package step's latest version from the real built-in feed index (or the version the step names)
/// are what is stored; a selection the request makes wins; a step whose feed holds nothing refuses the release and writes nothing. A request that selects
/// every package stores exactly what it sent, as before. The project read carries its default channel, and the release list finds a release by version.
/// </summary>
public class IntegrationReleasePackageResolution : IntegrationTestBase<IntegrationReleasePackageResolution>
{
    public IntegrationReleasePackageResolution() : base("ReleasePackageResolution", "squid_it_release_package_resolution")
    {
    }

    private sealed record World(int ProjectId, int DefaultChannelId, int FeedId, string WebPackage, string ApiPackage);

    [Fact]
    public async Task OnlyAProject_StoresTheDefaultChannel_TheNextVersion_AndEachStepsVersion()
    {
        var world = await CreateWorldAsync(apiDefaultVersion: "0.5.0");
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.2.0", "1.10.0", "2.0.0-rc.1", "latest");
        await AddReleaseAsync(world, "4.1.9");

        var created = await CreateAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId });

        created.ChannelId.ShouldBe(world.DefaultChannelId);
        created.Version.ShouldBe("4.1.10");
        (await StoredAsync(created.Id)).ShouldBe([("Deploy web", world.WebPackage, "1.10.0"), ("Deploy api", world.ApiPackage, "0.5.0")], "a pre-release and a tag that is not a version are never picked by default");
    }

    [Fact]
    public async Task APartialSelection_Wins_AndTheRestIsFilled()
    {
        var world = await CreateWorldAsync();
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.0.0", "1.1.0");
        await AddPackagesAsync(world.FeedId, world.ApiPackage, "3.0.0");

        var created = await CreateAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, Version = "1.0.0", SelectedPackages = [Selection("Deploy web", world.WebPackage, world.FeedId, "1.0.0")] });

        (await StoredAsync(created.Id)).ShouldBe([("Deploy web", world.WebPackage, "1.0.0"), ("Deploy api", world.ApiPackage, "3.0.0")]);
    }

    // What the release form sends: every package selected. It stores exactly that, in the order sent, whatever the feed holds.
    [Fact]
    public async Task AFullSelection_StoresExactlyWhatWasSent()
    {
        var world = await CreateWorldAsync();
        await AddPackagesAsync(world.FeedId, world.WebPackage, "9.9.9");

        var created = await CreateAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, ChannelId = world.DefaultChannelId, Version = "1.0.0", SelectedPackages = [Selection("Deploy api", world.ApiPackage, world.FeedId, "0.1.0"), Selection("Deploy web", world.WebPackage, world.FeedId, "0.2.0")] });

        (await StoredAsync(created.Id)).ShouldBe([("Deploy api", world.ApiPackage, "0.1.0"), ("Deploy web", world.WebPackage, "0.2.0")]);
    }

    // Not an AI agent: the release is stored as it always was, with no selection for the step without a version, and a warning naming it.
    [Fact]
    public async Task AStepWhoseFeedHoldsNothing_IsStoredWithoutASelection_AndAWarning()
    {
        var world = await CreateWorldAsync();
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.0.0");

        var created = await CreateEventAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, Version = "1.0.0" });

        (await StoredAsync(created.Release.Id)).ShouldBe([("Deploy web", world.WebPackage, "1.0.0")]);
        created.Warnings.ShouldHaveSingleItem().Key.ShouldBe("Deploy api");
    }

    [Fact]
    public async Task ADisabledStep_IsNotWorkedOut()
    {
        var world = await CreateWorldAsync();
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.0.0");
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { var processId = (await repository.Query<Project>(p => p.Id == world.ProjectId).SingleAsync().ConfigureAwait(false)).DeploymentProcessId; var step = await repository.Query<DeploymentStep>(s => s.Name == "Deploy api" && s.ProcessId == processId).SingleAsync().ConfigureAwait(false); step.IsDisabled = true; await unitOfWork.SaveChangesAsync().ConfigureAwait(false); });

        var created = await CreateEventAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, Version = "1.0.0" });

        (await StoredAsync(created.Release.Id)).ShouldBe([("Deploy web", world.WebPackage, "1.0.0")]);
        created.Warnings.ShouldBeNull();
    }

    // Two requests for one new version, both past the check: the unique index refuses the second, answered as the check would have.
    [Fact]
    public async Task TwoRequestsForOneVersion_OneIsStored_TheOtherIsADuplicate()
    {
        var world = await CreateWorldAsync(apiDefaultVersion: "1.0.0");
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.0.0");

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Record.ExceptionAsync(() => CreateAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, Version = "5.5.5" }))));

        results.Count(r => r == null).ShouldBe(1);
        results.Where(r => r != null).ShouldAllBe(r => r is ReleaseDuplicateVersionException);
        (await CountReleasesAsync(world.ProjectId)).ShouldBe(1);
    }

    [Fact]
    public async Task NoVersion_AndNoReleaseToCountOnFrom_IsRefused()
    {
        var world = await CreateWorldAsync(apiDefaultVersion: "1.0.0");
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.0.0");

        await Should.ThrowAsync<ReleaseVersionRequiredException>(() => CreateAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId }));
    }

    [Fact]
    public async Task ThePreview_ListsEveryPackage_TheLifecycle_AndEveryProblem_WritingNothing()
    {
        var world = await CreateWorldAsync();
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.0.0");
        await AddReleaseAsync(world, "1.0.0");

        var preview = await PreviewAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, Version = "1.0.0" });

        preview.LifecycleName.ShouldNotBeNullOrEmpty();
        preview.Packages.Select(p => (p.ActionName, p.Version, p.Source)).ShouldBe([("Deploy web", "1.0.0", ReleasePackageVersionSource.LatestInFeed), ("Deploy api", "", ReleasePackageVersionSource.Unresolved)]);
        preview.Problems.Select(p => p.Kind).ShouldBe([ReleasePreviewProblemKind.PackageVersionNotFound, ReleasePreviewProblemKind.VersionExists], ignoreOrder: true);
        (await CountReleasesAsync(world.ProjectId)).ShouldBe(1);
    }

    [Fact]
    public async Task TheChannelsRules_NarrowTheLatestVersion_AndRefuseASelectionTheyForbid()
    {
        var world = await CreateWorldAsync(apiDefaultVersion: "1.0.0");
        await AddPackagesAsync(world.FeedId, world.WebPackage, "1.5.0", "2.0.0");
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(new ChannelVersionRule { ChannelId = world.DefaultChannelId, ActionNames = "Deploy web", VersionRange = "[1.0,2.0)" }).ConfigureAwait(false); await unitOfWork.SaveChangesAsync().ConfigureAwait(false); });

        var preview = await PreviewAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, Version = "1.0.0" });
        var forbidden = await PreviewAsync(new CreateReleaseCommand { SpaceId = 1, ProjectId = world.ProjectId, Version = "1.0.0", SelectedPackages = [Selection("Deploy web", world.WebPackage, world.FeedId, "2.0.0")] });

        preview.Packages[0].Version.ShouldBe("1.5.0");
        preview.Problems.ShouldBeEmpty();
        forbidden.Problems.ShouldHaveSingleItem().Kind.ShouldBe(ReleasePreviewProblemKind.ChannelRuleViolation);
    }

    [Fact]
    public async Task TheProjectRead_CarriesItsDefaultChannel_AndTheReleaseList_FindsAVersion()
    {
        var world = await CreateWorldAsync();
        await AddReleaseAsync(world, "7.0.0");
        await AddReleaseAsync(world, "7.0.1");

        await Run<IProjectService>(async projects => (await projects.GetProjectByIdAsync(world.ProjectId, CancellationToken.None).ConfigureAwait(false)).Data.DefaultChannelId.ShouldBe(world.DefaultChannelId));

        await Run<IReleaseService>(async releases =>
        {
            var found = await releases.ListReleasesAsync(new ListReleasesRequest { SpaceId = 1, ProjectId = world.ProjectId, Version = "7.0.0", Take = 10 }, CancellationToken.None).ConfigureAwait(false);
            var all = await releases.ListReleasesAsync(new ListReleasesRequest { SpaceId = 1, ProjectId = world.ProjectId, Take = 10 }, CancellationToken.None).ConfigureAwait(false);

            found.Items.ShouldHaveSingleItem().Version.ShouldBe("7.0.0");
            all.TotalCount.ShouldBe(2);
        });
    }

    // ── World ───────────────────────────────────────────────────────────────

    // A project with two package steps deploying from the built-in feed: "Deploy web" names no version, "Deploy api" optionally names its own.
    private async Task<World> CreateWorldAsync(string apiDefaultVersion = null)
    {
        World world = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var lifecycle = await builder.CreateLifecycleAsync().ConfigureAwait(false);
            var environment = await builder.CreateEnvironmentAsync($"env-{Guid.NewGuid():N}").ConfigureAwait(false);
            await builder.CreateLifecyclePhaseAsync(lifecycle.Id, environment.Id).ConfigureAwait(false);
            var group = await builder.CreateProjectGroupAsync().ConfigureAwait(false);
            var variables = await builder.CreateVariableSetAsync().ConfigureAwait(false);
            var process = await builder.CreateDeploymentProcessAsync().ConfigureAwait(false);
            var project = await builder.CreateProjectAsync(variables.Id, process.Id, group.Id, lifecycle.Id, $"p-{Guid.NewGuid():N}").ConfigureAwait(false);
            var feed = await BuiltInFeedAsync(repository, unitOfWork).ConfigureAwait(false);
            var channel = await repository.Query<Channel>(c => c.ProjectId == project.Id && c.IsDefault).SingleAsync().ConfigureAwait(false);

            world = new World(project.Id, channel.Id, feed.Id, $"web-{Guid.NewGuid():N}", $"api-{Guid.NewGuid():N}");

            await AddPackageStepAsync(builder, process.Id, 1, "Deploy web", world.FeedId, world.WebPackage, null).ConfigureAwait(false);
            await AddPackageStepAsync(builder, process.Id, 2, "Deploy api", world.FeedId, world.ApiPackage, apiDefaultVersion).ConfigureAwait(false);
        });

        return world;
    }

    private static async Task AddPackageStepAsync(TestDataBuilder builder, int processId, int order, string name, int feedId, string packageId, string version)
    {
        var step = await builder.CreateDeploymentStepAsync(processId, order, name).ConfigureAwait(false);
        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, name, SpecialVariables.ActionTypes.TentaclePackage).ConfigureAwait(false);
        var properties = new List<(string, string)> { (SpecialVariables.Action.PackageFeedId, feedId.ToString()), (SpecialVariables.Action.PackageId, packageId) };

        if (version != null) properties.Add((SpecialVariables.Action.PackageVersion, version));

        await builder.CreateActionPropertiesAsync(action.Id, properties.ToArray()).ConfigureAwait(false);
    }

    private static async Task<ExternalFeed> BuiltInFeedAsync(IRepository repository, IUnitOfWork unitOfWork)
    {
        var existing = await repository.Query<ExternalFeed>(f => f.SpaceId == 1 && f.FeedType == BuiltInFeed.FeedType).FirstOrDefaultAsync().ConfigureAwait(false);

        if (existing != null) return existing;

        var feed = new ExternalFeed { Name = "Built-in", Slug = "built-in", FeedType = BuiltInFeed.FeedType, FeedUri = string.Empty, SpaceId = 1, Properties = "{}", PackageAcquisitionLocationOptions = "" };

        await repository.InsertAsync(feed).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

        return feed;
    }

    private Task AddPackagesAsync(int feedId, string packageId, params string[] versions) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var storeId = await StoreIdAsync(repository, unitOfWork);

        await repository.InsertAllAsync(versions.Select(v => new BuiltInPackage { SpaceId = 1, FeedId = feedId, PackageId = packageId, Version = v, FileExtension = ".zip", SizeBytes = 1, Sha256 = new string('0', 64), BlobKey = $"{packageId}/{v}", PublishedDate = DateTimeOffset.UtcNow, Source = "test", StoreId = storeId }).ToList()).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
    });

    // The package store the index rows point at: the one the database already has, or a new one.
    private static async Task<int> StoreIdAsync(IRepository repository, IUnitOfWork unitOfWork)
    {
        var existing = await repository.Query<Squid.Core.Persistence.Entities.PackageStorage.PackageStore>().FirstOrDefaultAsync();

        if (existing != null) return existing.Id;

        var store = new Squid.Core.Persistence.Entities.PackageStorage.PackageStore { Name = $"release-{Guid.NewGuid():N}", Kind = "FileSystem" };

        await repository.InsertAsync(store);
        await unitOfWork.SaveChangesAsync();

        return store.Id;
    }

    private Task AddReleaseAsync(World world, string version) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => await new TestDataBuilder(repository, unitOfWork).CreateReleaseAsync(world.ProjectId, world.DefaultChannelId, version).ConfigureAwait(false));

    private static CreateReleaseSelectedPackageDto Selection(string action, string packageId, int feedId, string version) => new() { ActionName = action, PackageReferenceName = packageId, FeedId = feedId, Version = version };

    // ── Reads ───────────────────────────────────────────────────────────────

    private async Task<ReleaseDto> CreateAsync(CreateReleaseCommand command) => (await CreateEventAsync(command)).Release;

    private async Task<Squid.Message.Events.Deployments.Release.ReleaseCreatedEvent> CreateEventAsync(CreateReleaseCommand command)
    {
        Squid.Message.Events.Deployments.Release.ReleaseCreatedEvent created = null;

        await Run<IReleaseService>(async releases => created = await releases.CreateReleaseAsync(command, CancellationToken.None).ConfigureAwait(false));

        return created;
    }

    private async Task<ReleasePreviewDto> PreviewAsync(CreateReleaseCommand command)
    {
        ReleasePreviewDto preview = null;

        await Run<IReleaseService>(async releases => preview = await releases.PreviewCreateReleaseAsync(command, ReleaseDraftOptions.Default, CancellationToken.None).ConfigureAwait(false));

        return preview;
    }

    private async Task<List<(string, string, string)>> StoredAsync(int releaseId)
    {
        List<(string, string, string)> stored = null;

        await Run<IRepository>(async repository => stored = (await repository.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == releaseId).OrderBy(p => p.Id).ToListAsync().ConfigureAwait(false)).Select(p => (p.ActionName, p.PackageReferenceName, p.Version)).ToList());

        return stored;
    }

    private async Task<int> CountReleasesAsync(int projectId)
    {
        var count = 0;

        await Run<IRepository>(async repository => count = await repository.QueryNoTracking<ReleaseEntity>(r => r.ProjectId == projectId).CountAsync().ConfigureAwait(false));

        return count;
    }
}
