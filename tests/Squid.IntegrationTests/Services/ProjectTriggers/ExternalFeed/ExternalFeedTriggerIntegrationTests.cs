using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Identity;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.ExternalFeed;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.IntegrationTests.Services.ProjectTriggers.ExternalFeedTests;

public class ExternalFeedTriggerIntegrationTests() : IntegrationTestBase<ExternalFeedTriggerIntegrationTests>("external-feed-trigger", "squid_test_external_feed_trigger")
{
    private const int Owner = 71;
    private readonly Clock _clock = new();
    private readonly Mock<IExternalFeedPackageVersionService> _versions = new(MockBehavior.Strict);
    private readonly Mock<IProjectTriggerAccess> _access = new(MockBehavior.Strict);
    private string[] _available = ["1.0.0"];
    private bool _queryFails;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaselineThenNewVersionCreatesRealReleaseAndRepeatedPollDoesNotDuplicate(bool helm)
    {
        var seed = await SeedAsync(helm);
        (await ScanAsync()).ShouldBe(1);
        await AssertEmptyAsync();
        var baseline = await StateAsync();
        baseline.Cursor.ShouldContain("1.0.0");

        _available = ["1.0.0", "1.2.0", "1.1.0"];
        _clock.Advance();
        (await ScanAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(1);
        await AssertReleaseAsync(seed, "1.2.0");

        _clock.Advance();
        (await ScanAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(0);
        await AssertReleaseAsync(seed, "1.2.0");
        (await StateAsync()).Cursor.ShouldContain("1.2.0");
    }

    [Fact]
    public async Task NewVersionCreatesReleaseWithoutLookingUpAnUnwatchedDynamicSibling()
    {
        var seed = await SeedAsync(helm: false, addDynamicSibling: true);
        await ScanAsync();
        await AssertEmptyAsync();

        _available = ["1.1.0"];
        _clock.Advance();
        (await ScanAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(1);

        await AssertReleaseAsync(seed, "1.1.0");
        _versions.Verify(v => v.ReadAllVersionsAsync(seed.FeedId, "web", It.IsAny<CancellationToken>()), Times.Exactly(2));
        _versions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ManualReleaseUsingObservedVersion_IsReusedInsteadOfDuplicated(bool helm)
    {
        var seed = await SeedAsync(helm);
        await ScanAsync();
        _available = ["1.1.0"];
        _clock.Advance();
        await ScanAsync();
        int releaseId;
        await using (var scope = OpenScope())
        {
            var result = await scope.Resolve<Squid.Core.Services.Deployments.Release.IReleaseService>()
                .CreateReleaseAsync(new Squid.Message.Commands.Deployments.Release.CreateReleaseCommand
                {
                    ProjectId = seed.Definition.ProjectId, SpaceId = 1, ChannelId = seed.ChannelId, Version = "1.0.0",
                    SelectedPackages = [new Squid.Message.Commands.Deployments.Release.CreateReleaseSelectedPackageDto
                    {
                        ActionName = "Deploy", PackageReferenceName = seed.Reference, FeedId = seed.FeedId, Version = "1.1.0"
                    }]
                }, default);
            releaseId = result.Release.Id;
        }

        (await ExecuteAsync()).ShouldBe(1);
        await AssertReleaseAsync(seed, "1.1.0");
        await Run<SquidDbContext>(async db => (await db.Set<ProjectTriggerRun>().SingleAsync()).ReleaseId.ShouldBe(releaseId));
    }

    [Fact]
    public async Task TwoTriggersWatchingSameVersion_CreateOnlyOneRelease()
    {
        var seed = await SeedAsync(false);
        await Run<SquidDbContext>(async db =>
        {
            db.Add(new ProjectTrigger
            {
                SpaceId = 1, ProjectId = seed.Definition.ProjectId, Name = "Second watcher", Description = "", Revision = 1,
                ExecutionUserId = Owner, TriggerType = seed.Definition.TriggerType,
                ActionType = seed.Definition.ActionType, ConfigurationJson = seed.Definition.ConfigurationJson
            });
            await db.SaveChangesAsync();
        });
        await ScanAsync();
        _available = ["1.1.0"];
        _clock.Advance();
        (await ScanAsync()).ShouldBe(2);
        (await Task.WhenAll(ExecuteAsync(), ExecuteAsync())).Sum().ShouldBe(2);
        await Run<SquidDbContext>(async db =>
        {
            var release = await db.Set<Release>().SingleAsync();
            var runs = await db.Set<ProjectTriggerRun>().ToListAsync();
            runs.Count.ShouldBe(2);
            runs.ShouldAllBe(r => r.Status == ProjectTriggerRunStatuses.ReleaseCreated && r.ReleaseId == release.Id);
            (await db.Set<ReleaseSelectedPackage>().SingleAsync()).Version.ShouldBe("1.1.0");
        });
    }

    [Fact]
    public async Task ListSummaryExposesTheExternalFeedChannel()
    {
        var seed = await SeedAsync(false);
        await using var scope = OpenScope();
        var db = scope.Resolve<SquidDbContext>();
        var project = await db.Set<Project>().SingleAsync(p => p.Id == seed.Definition.ProjectId);
        var channel = await db.Set<Channel>().SingleAsync(c => c.Id == seed.ChannelId);

        var page = await scope.Resolve<IProjectTriggerDataProvider>().ListAsync(project, 0, 20, default);

        var item = page.Items.ShouldHaveSingleItem();
        item.ChannelId.ShouldBe(seed.ChannelId);
        item.ChannelName.ShouldBe(channel.Name);
    }

    [Fact]
    public async Task ConcurrentObservationsAndWorkersCreateOnlyOneRunAndRelease()
    {
        var seed = await SeedAsync(false);
        await ScanAsync();
        _available = ["1.1.0"];
        TriggerObservation observation;
        await using (var scope = OpenScope())
            observation = await scope.Resolve<ExternalFeedTriggerHandler>().PollAsync(seed.Definition, (await StateAsync()).Cursor, _clock.GetUtcNow(), default);

        var observed = await Task.WhenAll(ObserveAsync(seed.TriggerId, observation), ObserveAsync(seed.TriggerId, observation));
        observed.Sum().ShouldBe(1);
        (await Task.WhenAll(ExecuteAsync(), ExecuteAsync())).Sum().ShouldBe(1);
        (await ObserveAsync(seed.TriggerId, observation)).ShouldBe(0);
        (await ExecuteAsync()).ShouldBe(0);
        await AssertReleaseAsync(seed, "1.1.0");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StrictQueryFailurePreservesCursorAndRecoveryObservesTheNewVersion(bool helm)
    {
        var seed = await SeedAsync(helm);
        await ScanAsync();
        var cursor = (await StateAsync()).Cursor;
        _available = ["1.1.0"];
        _queryFails = true;
        _clock.Advance();
        (await ScanAsync()).ShouldBe(1);
        var failed = await StateAsync();
        failed.Cursor.ShouldBe(cursor);
        failed.LastOutcome.ShouldContain("injected package query failure");
        await AssertEmptyAsync();

        _queryFails = false;
        _clock.Advance();
        await ScanAsync();
        (await ExecuteAsync()).ShouldBe(1);
        await AssertReleaseAsync(seed, "1.1.0");
    }

    [Fact]
    public async Task ReleaseSaveFailureRollsBackSnapshotsAndPackagesAndRetriesFrozenPlan()
    {
        var seed = await SeedAsync(false);
        await ScanAsync();
        _available = ["1.1.0"];
        _clock.Advance();
        await ScanAsync();
        var cursor = (await StateAsync()).Cursor;
        await Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION fail_external_feed_release() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected release package save failure'; END; $$;
            CREATE TRIGGER fail_external_feed_release AFTER INSERT ON release_selected_package
                FOR EACH ROW EXECUTE FUNCTION fail_external_feed_release();
            """));
        try
        {
            (await ExecuteAsync()).ShouldBe(1);
            await Run<SquidDbContext>(async db =>
            {
                (await db.Set<Release>().CountAsync()).ShouldBe(0);
                (await db.Set<ReleaseSelectedPackage>().CountAsync()).ShouldBe(0);
                (await db.Set<DeploymentProcessSnapshot>().CountAsync()).ShouldBe(0);
                (await db.Set<VariableSetSnapshot>().CountAsync()).ShouldBe(0);
                var run = await db.Set<ProjectTriggerRun>().SingleAsync();
                run.Status.ShouldBe(ProjectTriggerRunStatuses.Pending);
                run.Attempts.ShouldBe(1);
                run.ReleaseId.ShouldBeNull();
                run.NextAttemptAt.ShouldBeGreaterThan(_clock.GetUtcNow());
            });
            (await StateAsync()).Cursor.ShouldBe(cursor);
            (await ExecuteAsync()).ShouldBe(0);
        }
        finally
        {
            await Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(
                "DROP TRIGGER fail_external_feed_release ON release_selected_package; DROP FUNCTION fail_external_feed_release();"));
        }

        _queryFails = true;
        _clock.Advance();
        (await ExecuteAsync()).ShouldBe(1);
        await AssertReleaseAsync(seed, "1.1.0", 2);
        (await StateAsync()).Cursor.ShouldBe(cursor);
    }

    private ILifetimeScope OpenScope() => CurrentScope.BeginLifetimeScope(b =>
    {
        b.RegisterInstance<TimeProvider>(_clock);
        b.RegisterInstance(_access.Object).As<IProjectTriggerAccess>();
        b.RegisterInstance(_versions.Object).As<IExternalFeedPackageVersionService>();
        b.RegisterInstance<ICurrentUser>(new Actor());
    });

    private async Task<int> ScanAsync()
    {
        await using var scope = OpenScope();
        return await scope.Resolve<IProjectTriggerDueScanner>().ScanDueAsync(10);
    }

    private async Task<int> ExecuteAsync()
    {
        await using var scope = OpenScope();
        return await scope.Resolve<IProjectTriggerWorker>().ExecutePendingAsync(10);
    }

    private async Task<int> ObserveAsync(int id, TriggerObservation observation)
    {
        await using var scope = OpenScope();
        return await scope.Resolve<IProjectTriggerObserver>().ObserveAsync(id, observation);
    }

    private Task<ProjectTriggerState> StateAsync() => Run<SquidDbContext, ProjectTriggerState>(db => db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync());

    private Task AssertEmptyAsync() => Run<SquidDbContext>(async db =>
    {
        (await db.Set<ProjectTriggerRun>().CountAsync()).ShouldBe(0);
        (await db.Set<Release>().CountAsync()).ShouldBe(0);
    });

    private Task AssertReleaseAsync(Seed seed, string version, int attempts = 1) => Run<SquidDbContext>(async db =>
    {
        var release = await db.Set<Release>().SingleAsync();
        (release.ProjectId, release.ChannelId).ShouldBe((seed.Definition.ProjectId, seed.ChannelId));
        release.ProjectDeploymentProcessSnapshotId.ShouldBeGreaterThan(0);
        release.ProjectVariableSetSnapshotId.ShouldBeGreaterThan(0);
        (await db.Set<DeploymentProcessSnapshot>().CountAsync()).ShouldBe(1);
        (await db.Set<VariableSetSnapshot>().CountAsync()).ShouldBe(1);
        var selected = await db.Set<ReleaseSelectedPackage>().SingleAsync();
        (selected.ReleaseId, selected.ActionName, selected.PackageReferenceName, selected.FeedId, selected.Version)
            .ShouldBe((release.Id, "Deploy", seed.Reference, seed.FeedId, version));
        var run = await db.Set<ProjectTriggerRun>().SingleAsync();
        run.Status.ShouldBe(ProjectTriggerRunStatuses.ReleaseCreated);
        run.ReleaseId.ShouldBe(release.Id);
        run.Attempts.ShouldBe(attempts);
    });

    private async Task<Seed> SeedAsync(bool helm, bool addDynamicSibling = false)
    {
        await using var scope = OpenScope();
        var db = scope.Resolve<SquidDbContext>();
        var builder = new TestDataBuilder(scope.Resolve<IRepository>(), db);
        var lifecycle = await builder.CreateLifecycleAsync();
        var variables = await builder.CreateVariableSetAsync();
        var project = await builder.CreateProjectAsync(variables.Id, 0, 1, lifecycle.Id);
        var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
        var process = await builder.CreateDeploymentProcessAsync();
        process.ProjectId = project.Id;
        await builder.UpdateProjectProcessIdAsync(project, process.Id);
        await builder.UpdateVariableSetOwnerAsync(variables, project.Id);
        var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Web");
        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Deploy");
        var feed = new Squid.Core.Persistence.Entities.Deployments.ExternalFeed
        {
            SpaceId = 1, Name = "Packages", Slug = "packages", FeedType = helm ? "Helm" : "Docker",
            FeedUri = "https://example.invalid/packages"
        };
        db.Add(feed);
        await db.SaveChangesAsync();
        var reference = helm ? "web" : "container";
        if (helm)
            await builder.CreateActionPropertiesAsync(action.Id,
                (SpecialVariables.Action.PackageFeedId, feed.Id.ToString()), (SpecialVariables.Action.PackageId, "web"));
        else
            await builder.CreateActionPropertiesAsync(action.Id, (KubernetesProperties.Containers,
                JsonSerializer.Serialize(new[] { new { Name = reference, PackageId = "web", FeedId = feed.Id.ToString() } })));

        if (addDynamicSibling)
        {
            var sibling = await builder.CreateDeploymentStepAsync(process.Id, 2, "Dynamic package");
            var dynamicAction = await builder.CreateDeploymentActionAsync(sibling.Id, 1, "Deploy dynamic package");
            await builder.CreateActionPropertiesAsync(dynamicAction.Id,
                (SpecialVariables.Action.PackageFeedId, feed.Id.ToString()), (SpecialVariables.Action.PackageId, "#{Package.Id}"));
        }

        var configuration = JsonSerializer.Serialize(new { schemaVersion = 1, channelId = channel.Id, actionName = "Deploy", packageReferenceName = reference });
        var trigger = new ProjectTrigger
        {
            SpaceId = 1, ProjectId = project.Id, Name = "Packages", Description = "", Revision = 1,
            ExecutionUserId = Owner, TriggerType = ProjectTriggerTypes.ExternalFeed,
            ActionType = ProjectTriggerActions.CreateRelease, ConfigurationJson = configuration
        };
        db.Add(trigger);
        await db.SaveChangesAsync();
        var definition = new ProjectTriggerDefinition(project.Id, 1, trigger.TriggerType, trigger.ActionType, configuration);
        _access.Setup(x => x.EnsureActionAsync(Owner, It.IsAny<ProjectTriggerDefinition>(), It.IsAny<TriggerResourceScope>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _access.Setup(x => x.EnsureProjectAsync(Owner, project.Id, 1, Permission.FeedView, It.IsAny<CancellationToken>())).ReturnsAsync(project);
        _versions.Setup(x => x.ReadAllVersionsAsync(feed.Id, "web", It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(_queryFails
                ? FeedVersionListing.Failed(_available.ToList(), "injected package query failure")
                : FeedVersionListing.Of(_available.ToList())));
        return new Seed(trigger.Id, channel.Id, feed.Id, reference, definition);
    }

    private sealed record Seed(int TriggerId, int ChannelId, int FeedId, string Reference, ProjectTriggerDefinition Definition);
    private sealed class Actor : ICurrentUser
    {
        public int? Id => Owner;
        public string Name => "Feed operator";
        public bool IsInternal => false;
    }
    private sealed class Clock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 4, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now = _now.AddMinutes(2);
    }
}
