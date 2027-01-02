using System.Threading;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Identity;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Requests.Deployments.ExternalFeed;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Message.Constants;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Core.Services.ProjectTriggers.Scheduled;
using Squid.Message.Commands.Deployments.Release;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Jobs;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using EnvironmentEntity = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.ProjectTriggers.Actions;

public class TriggerBusinessActionsTests() : IntegrationTestBase<TriggerBusinessActionsTests>("trigger-actions", "squid_test_trigger_actions")
{
    [Fact]
    public async Task SameChannelConcurrentAutomaticReleases_GetDistinctVersionsAndRealSnapshots()
    {
        var seed = await SeedProjectAsync();
        var definition = seed.Definition(ProjectTriggerActions.CreateRelease);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;

        Task Worker() => Run<SquidDbContext, ITriggerBusinessActions>(async (db, actions) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            if (Interlocked.Increment(ref started) == 2) ready.SetResult();
            await start.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var result = await actions.ExecuteAsync(definition, definition.ActionType, new() { ChannelId = seed.ChannelId }, default);
            result.ReleaseId.ShouldBeGreaterThan(0);
            await transaction.CommitAsync();
        });

        var workers = Task.WhenAll(Worker(), Worker());
        await ready.Task.WaitAsync(TimeSpan.FromSeconds(15));
        start.SetResult();
        await workers.WaitAsync(TimeSpan.FromSeconds(30));

        await Run<SquidDbContext>(async db =>
        {
            var releases = await db.Set<Release>().OrderBy(r => r.Version).ToListAsync();
            releases.Select(r => r.Version).ShouldBe(new[] { "1.0.0", "1.0.1" });
            releases.ShouldAllBe(r => r.ProjectDeploymentProcessSnapshotId > 0 && r.ProjectVariableSetSnapshotId > 0);
            (await db.Set<DeploymentProcessSnapshot>().CountAsync()).ShouldBe(1);
            (await db.Set<VariableSetSnapshot>().CountAsync()).ShouldBe(1);
        });
    }

    [Fact]
    public async Task Release_PersistsFrozenPackagesAndNeverCallsTheFeedInTheBusinessTransaction()
    {
        var seed = await SeedProjectAsync();
        var (actorId, feedId) = await SeedFeedPackageAsync();
        var versions = new Mock<IExternalFeedPackageVersionService>(MockBehavior.Strict);
        await using var scope = CurrentScope.BeginLifetimeScope(b =>
        {
            b.RegisterInstance<ICurrentUser>(new Actor(actorId));
            b.RegisterInstance(versions.Object);
        });
        var db = scope.Resolve<SquidDbContext>();
        versions.Setup(x => x.ReadCompleteVersionsAsync(feedId, "web", It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                db.Database.CurrentTransaction.ShouldBeNull();
                return FeedVersionListing.Of(["2.3.4", "2.2.0"]);
            });
        var definition = seed.Definition(ProjectTriggerActions.CreateRelease) with { TriggerType = ProjectTriggerTypes.ExternalFeed };
        var plan = new TriggerActionPlan { ChannelId = seed.ChannelId, Version = "published-23" };
        var resolver = scope.Resolve<ITriggerReleasePackageResolver>();
        await resolver.PrepareAsync(definition, plan, default);
        await using var tx = await db.Database.BeginTransactionAsync();
        await Should.ThrowAsync<InvalidOperationException>(() => resolver.PrepareAsync(definition, new() { ChannelId = seed.ChannelId }, default));
        var result = await scope.Resolve<ITriggerBusinessActions>().ExecuteAsync(definition, definition.ActionType, plan, default);
        await tx.CommitAsync();

        var release = await db.Set<Release>().AsNoTracking().SingleAsync();
        release.Version.ShouldBe("published-23");
        release.Id.ShouldBe(result.ReleaseId);
        var selected = await db.Set<ReleaseSelectedPackage>().AsNoTracking().SingleAsync();
        (selected.ReleaseId, selected.ActionName, selected.PackageReferenceName, selected.FeedId, selected.Version)
            .ShouldBe((release.Id, "Deploy", "web", feedId, "2.3.4"));
        versions.Verify(x => x.ReadCompleteVersionsAsync(feedId, "web", It.IsAny<CancellationToken>()), Times.Once);
        versions.VerifyNoOtherCalls();
    }

    // Dedup runs before any version is allocated, so a manual pre-release in the Channel cannot make reuse fail with a versioning error.
    [Fact]
    public async Task ExistingReleaseIsReusedBeforeVersionAllocation_EvenWithAManualPrerelease()
    {
        var seed = await SeedProjectAsync();
        var (actorId, feedId) = await SeedFeedPackageAsync();
        var versions = new Mock<IExternalFeedPackageVersionService>(MockBehavior.Strict);
        await using var scope = CurrentScope.BeginLifetimeScope(b =>
        {
            b.RegisterInstance<ICurrentUser>(new Actor(actorId));
            b.RegisterInstance(versions.Object);
        });
        var db = scope.Resolve<SquidDbContext>();
        var builder = new TestDataBuilder(scope.Resolve<IRepository>(), db);
        var manual = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0.0-rc.1");
        var processId = (await db.Set<Project>().SingleAsync()).DeploymentProcessId;
        var snapshots = scope.Resolve<IDeploymentSnapshotService>();
        manual.ProjectDeploymentProcessSnapshotId = (await snapshots.SnapshotProcessFromIdAsync(processId)).Id;
        var orphan = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0.0-rc.2");
        orphan.ProjectDeploymentProcessSnapshotId = int.MaxValue;
        foreach (var release in new[] { manual, orphan })
        {
            db.Add(new ReleaseSelectedPackage
            {
                ReleaseId = release.Id, ActionName = "Deploy", PackageReferenceName = "web", FeedId = feedId, Version = "2.3.4"
            });
        }

        (await db.Set<DeploymentAction>().SingleAsync()).Name = "DEPLOY";
        await db.SaveChangesAsync();
        versions.Setup(x => x.ReadCompleteVersionsAsync(feedId, "web", It.IsAny<CancellationToken>()))
            .ReturnsAsync(FeedVersionListing.Of(["2.3.4", "2.2.0"]));

        var definition = new ProjectTriggerDefinition(
            seed.ProjectId, 1, ProjectTriggerTypes.ExternalFeed, ProjectTriggerActions.CreateRelease, "{}");
        var plan = new TriggerActionPlan { ChannelId = seed.ChannelId };
        await scope.Resolve<ITriggerReleasePackageResolver>().PrepareAsync(definition, plan, default);
        plan.ExternalFeedChanges = [plan.SelectedPackages.Single()];

        await using var tx = await db.Database.BeginTransactionAsync();
        var result = await scope.Resolve<ITriggerBusinessActions>().ExecuteAsync(definition, definition.ActionType, plan, default);
        await tx.CommitAsync();

        result.ReleaseId.ShouldBe(manual.Id);
        result.ReleaseReused.ShouldBeTrue();
        (await db.Set<Release>().CountAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task DeployNewRelease_CreatesOneReleaseDeploymentAndPendingTaskInsideCallerTransaction()
    {
        var seed = await SeedProjectAsync();
        var definition = seed.Definition(ProjectTriggerActions.DeployNewRelease);
        await Run<SquidDbContext, ITriggerBusinessActions, ISquidBackgroundJobClient>(async (db, actions, jobs) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var result = await actions.ExecuteAsync(definition, definition.ActionType, new() { ChannelId = seed.ChannelId, EnvironmentId = seed.EnvironmentId }, default);

            var deployment = await db.Set<Deployment>().SingleAsync();
            deployment.Id.ShouldBe(result.DeploymentId.Value);
            deployment.ReleaseId.ShouldBe(result.ReleaseId);
            deployment.TaskId.ShouldBe(result.TaskId);
            (await db.Set<ServerTask>().SingleAsync()).State.ShouldBe(TaskState.Pending);
            ((MockSquidBackgroundJobClient)jobs).EnqueuedJobs.ShouldBeEmpty();
            await transaction.RollbackAsync();
        });

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Deployment>().CountAsync()).ShouldBe(0);
            (await db.Set<Release>().CountAsync()).ShouldBe(0);
            (await db.Set<ServerTask>().CountAsync()).ShouldBe(0);
            (await db.Set<VariableSetSnapshot>().CountAsync()).ShouldBe(0);
        });
    }

    [Fact]
    public async Task DeploymentPrecheckFailure_RollsBackNewReleaseAndSnapshots()
    {
        var seed = await SeedProjectAsync();
        var other = await Run<SquidDbContext, int>(async db =>
        {
            var env = new EnvironmentEntity { Name = "Outside lifecycle", Slug = "outside", SpaceId = 1, Description = "" };
            db.Add(env);
            await db.SaveChangesAsync();
            return env.Id;
        });
        var plan = new TriggerActionPlan { ChannelId = seed.ChannelId, EnvironmentId = other };

        await Should.ThrowAsync<DeploymentValidationException>(() => ExecuteAsync(seed.Definition(ProjectTriggerActions.DeployNewRelease), plan));
        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Release>().CountAsync()).ShouldBe(0);
            (await db.Set<DeploymentProcessSnapshot>().CountAsync()).ShouldBe(0);
            (await db.Set<ServerTask>().CountAsync()).ShouldBe(0);
        });
    }

    [Theory]
    [InlineData("empty-targets")]
    [InlineData("foreign-machine")]
    [InlineData("wrong-machine-environment")]
    [InlineData("disabled-machine")]
    [InlineData("unhealthy-machine")]
    [InlineData("foreign-release")]
    [InlineData("foreign-channel")]
    [InlineData("foreign-destination")]
    [InlineData("foreign-source")]
    [InlineData("different-catchup-source")]
    public async Task ErroneousPlans_CannotExpandDeploymentScope(string problem)
    {
        var seed = await SeedProjectAsync();
        var created = await ExecuteAsync(seed.Definition(ProjectTriggerActions.CreateRelease), new() { ChannelId = seed.ChannelId });
        var definition = seed.Definition(ProjectTriggerActions.AutoDeploy);
        var baseline = await SeedSuccessAsync(seed, created.ReleaseId);
        var plan = new TriggerActionPlan { ChannelId = seed.ChannelId, EnvironmentId = seed.EnvironmentId, ReleaseId = created.ReleaseId, BaselineDeploymentId = baseline };
        await Run<SquidDbContext>(async db =>
        {
            var machine = await db.Set<Machine>().SingleAsync();
            plan.SpecificMachineIds = [machine.Id];
            switch (problem)
            {
                case "empty-targets": plan.SpecificMachineIds.Clear(); break;
                case "foreign-machine": machine.SpaceId = 2; break;
                case "wrong-machine-environment": machine.EnvironmentIds = "[999]"; break;
                case "disabled-machine": machine.IsDisabled = true; break;
                case "unhealthy-machine": machine.HealthStatus = MachineHealthStatus.Unhealthy; break;
                case "foreign-release": (await db.Set<Release>().SingleAsync()).ProjectId = 999; break;
                case "foreign-channel": (await db.Set<Channel>().SingleAsync()).ProjectId = 999; break;
                case "foreign-destination": (await db.Set<EnvironmentEntity>().SingleAsync()).SpaceId = 2; break;
                case "foreign-source":
                case "different-catchup-source":
                    var other = new EnvironmentEntity { Name = "Source", Slug = "source", Description = "", SpaceId = problem == "foreign-source" ? 2 : 1 };
                    db.Add(other);
                    await db.SaveChangesAsync();
                    plan.SourceEnvironmentId = other.Id;
                    if (problem == "foreign-source") definition = seed.Definition(ProjectTriggerActions.DeployLatestRelease);
                    break;
            }
            await db.SaveChangesAsync();
        });

        var rejection = await Should.ThrowAsync<TriggerActionRejectedException>(() => ExecuteAsync(definition, plan));
        if (problem == "different-catchup-source") rejection.Message.ShouldContain("same environment");
        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Deployment>().Select(d => d.Id).ToArrayAsync()).ShouldBe(new[] { baseline });
            (await db.Set<ServerTask>().CountAsync()).ShouldBe(1);
        });
    }

    [Fact]
    public async Task AutoDeploy_PersistsOnlyNamedMachinesAndPreservesGuidedFailure()
    {
        var seed = await SeedProjectAsync();
        var created = await ExecuteAsync(seed.Definition(ProjectTriggerActions.CreateRelease), new() { ChannelId = seed.ChannelId });
        var definition = seed.Definition(ProjectTriggerActions.AutoDeploy);
        var plan = new TriggerActionPlan
        {
            EnvironmentId = seed.EnvironmentId, ReleaseId = created.ReleaseId, SpecificMachineIds = [seed.MachineId], UseGuidedFailure = true
        };
        (await Should.ThrowAsync<TriggerActionRejectedException>(() => ExecuteAsync(definition, plan))).Message.ShouldContain("successful baseline");
        await SeedSuccessAsync(seed, created.ReleaseId);
        var result = await ExecuteAsync(definition, plan);

        await Run<SquidDbContext>(async db =>
        {
            var deployment = await db.Set<Deployment>().SingleAsync(d => d.Id == result.DeploymentId);
            var payload = DeploymentTargetFinder.ParseRequestPayload(deployment.Json);
            payload.SpecificMachineIds.ShouldBe(new[] { seed.MachineId });
            deployment.MachineId.ShouldBe(seed.MachineId);
            payload.UseGuidedFailure.ShouldBeTrue();
            result.ReleaseId.ShouldBe(created.ReleaseId);
            (await db.Set<Release>().CountAsync()).ShouldBe(1);
        });
    }

    [Fact]
    public async Task PromotionsRequireSuccessfulSourceHistoryAndHonorTheFrozenBaseline()
    {
        var seed = await SeedProjectAsync();
        var v1 = await ExecuteAsync(seed.Definition(ProjectTriggerActions.CreateRelease), new() { ChannelId = seed.ChannelId });
        var v2 = await ExecuteAsync(seed.Definition(ProjectTriggerActions.CreateRelease), new() { ChannelId = seed.ChannelId });
        var plan = new TriggerActionPlan { SourceEnvironmentId = seed.EnvironmentId, EnvironmentId = seed.EnvironmentId, ReleaseId = v1.ReleaseId };
        var promotion = seed.Definition(ProjectTriggerActions.DeployLatestRelease);
        await Should.ThrowAsync<TriggerActionRejectedException>(() => ExecuteAsync(promotion, plan));

        var baseline = await SeedSuccessAsync(seed, v1.ReleaseId, DateTimeOffset.UtcNow.AddMinutes(-5));
        await SeedSuccessAsync(seed, v2.ReleaseId);
        plan.BaselineDeploymentId = baseline;
        var result = await ExecuteAsync(promotion, plan);
        result.ReleaseId.ShouldBe(v1.ReleaseId);
        plan.ReleaseId = v2.ReleaseId;
        await Should.ThrowAsync<TriggerActionRejectedException>(() => ExecuteAsync(promotion, plan));
    }

    [Fact]
    public async Task NewReleaseRequiresCallerTransactionAndConsistentActionType()
    {
        var seed = await SeedProjectAsync();
        var definition = seed.Definition(ProjectTriggerActions.CreateRelease);
        var plan = new TriggerActionPlan { ChannelId = seed.ChannelId };
        await Run<SquidDbContext, ITriggerBusinessActions>(async (db, actions) =>
        {
            await Should.ThrowAsync<InvalidOperationException>(() => actions.ExecuteAsync(definition, definition.ActionType, plan, default));
            await using var tx = await db.Database.BeginTransactionAsync();
            await Should.ThrowAsync<TriggerActionRejectedException>(() => actions.ExecuteAsync(definition, ProjectTriggerActions.AutoDeploy, plan, default));
            (await db.Set<Release>().AnyAsync()).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task ScheduledReleaseSelectionUsesTheChannelAndItsEffectiveFirstPhase()
    {
        var seed = await SeedProjectAsync();
        await using var scope = CurrentScope.BeginLifetimeScope();
        var db = scope.Resolve<SquidDbContext>();
        var data = scope.Resolve<ITriggerActionDataProvider>();
        var builder = new TestDataBuilder(scope.Resolve<IRepository>(), db);
        var channel = await db.Set<Channel>().SingleAsync(c => c.Id == seed.ChannelId);
        channel.LifecycleId = null;
        await db.SaveChangesAsync();

        var otherLifecycle = await builder.CreateLifecycleAsync("Blue lifecycle");
        var blue = await builder.CreateChannelAsync(seed.ProjectId, otherLifecycle.Id, "Blue");
        var blueEnvironment = await builder.CreateEnvironmentAsync("Blue test");
        await builder.CreateLifecyclePhaseAsync(otherLifecycle.Id, blueEnvironment.Id);

        (await data.IsFirstPhaseEnvironmentAsync(1, seed.ProjectId, seed.ChannelId, seed.EnvironmentId, default)).ShouldBeTrue();
        (await data.IsFirstPhaseEnvironmentAsync(1, seed.ProjectId, blue.Id, seed.EnvironmentId, default)).ShouldBeFalse();
        (await data.IsFirstPhaseEnvironmentAsync(1, seed.ProjectId, blue.Id, blueEnvironment.Id, default)).ShouldBeTrue();
        (await data.IsFirstPhaseEnvironmentAsync(2, seed.ProjectId, blue.Id, blueEnvironment.Id, default)).ShouldBeFalse();

        await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "2.0");
        var newest = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0");
        await builder.CreateReleaseAsync(seed.ProjectId, blue.Id, "3.0");
        var instant = DateTimeOffset.UtcNow;
        await db.Set<Release>().Where(r => r.ProjectId == seed.ProjectId).ExecuteUpdateAsync(set => set.SetProperty(r => r.CreatedDate, instant));
        (await data.GetLatestReleaseIdAsync(1, seed.ProjectId, seed.ChannelId, default)).ShouldBe(newest.Id);
        (await data.GetLatestReleaseIdAsync(2, seed.ProjectId, seed.ChannelId, default)).ShouldBeNull();
    }

    [Fact]
    public async Task SuccessfulHistory_FiltersScopeChannelAndTargetRunsAndOrdersCompletionTiesDeterministically()
    {
        var seed = await SeedProjectAsync();
        await using var scope = CurrentScope.BeginLifetimeScope();
        var db = scope.Resolve<SquidDbContext>();
        var builder = new TestDataBuilder(scope.Resolve<IRepository>(), db);
        var blue = await builder.CreateChannelAsync(seed.ProjectId, 1, "Blue");
        var v18 = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.8");
        var v19 = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.9");
        var blue18 = await builder.CreateReleaseAsync(seed.ProjectId, blue.Id, "1.8");
        var instant = new DateTimeOffset(2026, 1, 2, 0, 0, 0, TimeSpan.Zero);

        async Task<Deployment> Complete(Release release, int minutes, string state = TaskState.Success, int journalSpace = 1,
            int? deploymentChannel = null, string taskState = TaskState.Success)
        {
            var task = await builder.CreateServerTaskAsync(taskState);
            task.ProjectId = seed.ProjectId;
            task.EnvironmentId = seed.EnvironmentId;
            var deployment = await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, release.Id,
                task.Id, deploymentChannel ?? release.ChannelId);
            db.Add(new DeploymentCompletion { SpaceId = journalSpace, DeploymentId = deployment.Id, CompletedTime = instant.AddMinutes(minutes), State = state });
            await db.SaveChangesAsync();
            return deployment;
        }

        await Complete(v18, 1);
        var stable = await Complete(v18, 1);
        stable.Json = """{"specificMachineIds":null,"ExcludedMachineIds":[],"SkipActionIds":[44,55]}""";
        stable.ProcessSnapshotId = 778;
        stable.VariableSetSnapshotId = 779;
        var latest = await Complete(blue18, 2);
        await Complete(v19, 3, TaskState.Failed);
        await Complete(v19, 4, journalSpace: 2);
        await Complete(v19, 5, deploymentChannel: blue.Id);
        await Complete(v19, 6, taskState: TaskState.Executing);
        var target = await Complete(v18, 7);
        (await Complete(v19, 8)).Json = """{"sPeCiFiCMachineIds":["123"]}""";
        (await Complete(v19, 9)).Json = """{"excludedmachineids":[456]}""";
        (await Complete(v19, 10)).MachineId = seed.MachineId;
        (await Complete(v19, 11)).Json = """{"SpecificMachineIds":"unreadable"}""";
        var trigger = new ProjectTrigger
        {
            SpaceId = 1, ProjectId = seed.ProjectId, TriggerType = "Test", ActionType = ProjectTriggerActions.AutoDeploy,
            Name = "Repair", ConfigurationJson = "{}", ExecutionUserId = 1
        };
        db.Add(trigger);
        await db.SaveChangesAsync();
        db.Add(new ProjectTriggerRun
        {
            TriggerId = trigger.Id, Revision = 1, ExecutionUserId = 1, TriggerType = trigger.TriggerType, ActionType = trigger.ActionType,
            ConfigurationJson = "{}", SourceKey = "machine", OccurrenceKey = "1", EvidenceJson = "{}", Status = ProjectTriggerRunStatuses.Dispatched,
            ObservedAt = instant, NextAttemptAt = instant, ReleaseId = v18.Id, DeploymentId = target.Id
        });
        await db.SaveChangesAsync();

        var history = scope.Resolve<ITriggerDeploymentHistory>();
        var anyChannel = await history.FindLatestSuccessfulAsync(1, seed.ProjectId, seed.EnvironmentId);
        anyChannel.DeploymentId.ShouldBe(latest.Id);
        var baseline = await history.FindLatestSuccessfulAsync(1, seed.ProjectId, seed.EnvironmentId, seed.ChannelId);
        baseline.DeploymentId.ShouldBe(stable.Id);
        baseline.ReleaseId.ShouldBe(v18.Id);
        baseline.RequestJson.ShouldBe(stable.Json);
        baseline.ProcessSnapshotId.ShouldBe(778);
        baseline.VariableSetSnapshotId.ShouldBe(779);
        (await history.FindLatestSuccessfulAsync(2, seed.ProjectId, seed.EnvironmentId)).ShouldBeNull();
        (await history.FindLatestSuccessfulAsync(1, 999, seed.EnvironmentId)).ShouldBeNull();
        (await history.FindLatestSuccessfulAsync(1, seed.ProjectId, 999)).ShouldBeNull();
    }

    // Deduplication looks for one release holding every frozen selection. Matching each selection independently would combine
    // A=1.1 from one release with B=1.1 from another and skip the (A=1.1, B=1.1) release forever.
    [Fact]
    public async Task ReleaseDeduplication_ReusesOnlyAReleaseHoldingEverySelectedPackage()
    {
        var seed = await SeedProjectAsync();
        var feedId = await Run<SquidDbContext, int>(async db =>
        {
            var feed = new ExternalFeed { SpaceId = 1, Name = "Packages", Slug = "packages", FeedType = "NuGet", FeedUri = "https://example.invalid/packages" };
            db.Add(feed);
            await db.SaveChangesAsync();
            return feed.Id;
        });
        await using var scope = CurrentScope.BeginLifetimeScope();
        var snapshots = scope.Resolve<IDeploymentSnapshotService>();
        var latestMatch = await Run<SquidDbContext, int>(async db =>
        {
            var builder = new TestDataBuilder(new EfRepository(db), db);
            var a = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0");
            var b = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "2.0");
            var c = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "3.0");
            var processId = (await db.Set<Project>().SingleAsync()).DeploymentProcessId;
            var snapshot = await snapshots.SnapshotProcessFromIdAsync(processId);
            foreach (var release in new[] { a, b, c }) release.ProjectDeploymentProcessSnapshotId = snapshot.Id;
            db.AddRange(
                new ReleaseSelectedPackage { ReleaseId = a.Id, ActionName = "Deploy", PackageReferenceName = "web", FeedId = feedId, Version = "1.1" },
                new ReleaseSelectedPackage { ReleaseId = a.Id, ActionName = "Deploy", PackageReferenceName = "worker", FeedId = feedId, Version = "1.0" },
                new ReleaseSelectedPackage { ReleaseId = b.Id, ActionName = "Deploy", PackageReferenceName = "web", FeedId = feedId, Version = "1.0" },
                new ReleaseSelectedPackage { ReleaseId = b.Id, ActionName = "Deploy", PackageReferenceName = "worker", FeedId = feedId, Version = "1.1" },
                new ReleaseSelectedPackage { ReleaseId = c.Id, ActionName = "Deploy", PackageReferenceName = "web", FeedId = feedId, Version = "1.1" },
                new ReleaseSelectedPackage { ReleaseId = c.Id, ActionName = "Deploy", PackageReferenceName = "worker", FeedId = feedId, Version = "1.0" },
                new ReleaseSelectedPackage { ReleaseId = c.Id, ActionName = "Unnamed", PackageReferenceName = "", FeedId = feedId, Version = "1.0" });
            await db.SaveChangesAsync();
            return c.Id;
        });

        var data = scope.Resolve<ITriggerActionDataProvider>();

        var crossed = new[]
        {
            new CreateReleaseSelectedPackageDto { ActionName = "Deploy", PackageReferenceName = "web", FeedId = feedId, Version = "1.1" },
            new CreateReleaseSelectedPackageDto { ActionName = "Deploy", PackageReferenceName = "worker", FeedId = feedId, Version = "1.1" }
        };
        var existing = new[]
        {
            new CreateReleaseSelectedPackageDto { ActionName = "Deploy", PackageReferenceName = "web", FeedId = feedId, Version = "1.1" },
            new CreateReleaseSelectedPackageDto { ActionName = "Deploy", PackageReferenceName = "worker", FeedId = feedId, Version = "1.0" }
        };
        var reorderedCasing = new[]
        {
            new CreateReleaseSelectedPackageDto { ActionName = "deploy", PackageReferenceName = "WORKER", FeedId = feedId, Version = "1.0" },
            new CreateReleaseSelectedPackageDto { ActionName = "deploy", PackageReferenceName = "WEB", FeedId = feedId, Version = "1.1" }
        };

        (await data.FindReleasesMatchingPackagesAsync(1, seed.ProjectId, seed.ChannelId, crossed, default)).ShouldBeEmpty();
        (await data.FindReleasesMatchingPackagesAsync(1, seed.ProjectId, seed.ChannelId, existing, default)).First().ReleaseId.ShouldBe(latestMatch);
        (await data.FindReleasesMatchingPackagesAsync(1, seed.ProjectId, seed.ChannelId, reorderedCasing, default)).First().ReleaseId.ShouldBe(latestMatch);
        (await data.FindReleasesMatchingPackagesAsync(1, seed.ProjectId, seed.ChannelId,
            [new CreateReleaseSelectedPackageDto { ActionName = "Unnamed", FeedId = feedId, Version = "1.0" }], default)).First().ReleaseId.ShouldBe(latestMatch);
        (await data.FindReleasesMatchingPackagesAsync(1, seed.ProjectId, seed.ChannelId,
            [new CreateReleaseSelectedPackageDto { ActionName = "Deploy", PackageReferenceName = "web", FeedId = feedId, Version = "9.9" }], default)).ShouldBeEmpty();
        (await data.FindReleasesMatchingPackagesAsync(2, seed.ProjectId, seed.ChannelId, existing, default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AutoDeploy_AfterPartialCanaryDeployment_DoesNotDowngradeNewerMachine()
    {
        var seed = await SeedProjectAsync();
        var (m2Id, v1Id, v2Id) = await Run<SquidDbContext, (int, int, int)>(async db =>
        {
            var builder = new TestDataBuilder(new EfRepository(db), db);
            var m2 = await builder.CreateMachineAsync(seed.EnvironmentId, "web-2", "web", """{"CommunicationStyle":"KubernetesApi"}""");
            m2.HealthStatus = MachineHealthStatus.Healthy;
            var v1 = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0.0");
            var v2 = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "2.0.0");
            var project = await db.Set<Project>().SingleAsync(p => p.Id == seed.ProjectId);
            var snapshots = CurrentScope.Resolve<IDeploymentSnapshotService>();
            var processSnapshot = await snapshots.SnapshotProcessFromIdAsync(project.DeploymentProcessId);
            var varSnapshot = await snapshots.SnapshotVariableSetFromIdsAsync([project.VariableSetId]);

            var t1 = await builder.CreateServerTaskAsync();
            t1.ProjectId = seed.ProjectId;
            t1.EnvironmentId = seed.EnvironmentId;
            t1.CompletedTime = DateTimeOffset.UtcNow.AddMinutes(-20);
            var d1 = await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, v1.Id, t1.Id, seed.ChannelId);
            d1.ProcessSnapshotId = processSnapshot.Id;
            d1.VariableSetSnapshotId = varSnapshot.Id;
            d1.DeployedToMachineIds = $"[{seed.MachineId}]";
            d1.Json = System.Text.Json.JsonSerializer.Serialize(new { ReleaseId = v1.Id, EnvironmentId = seed.EnvironmentId });
            await builder.CreateDeploymentCompletionAsync(d1.Id, completedTime: t1.CompletedTime);

            // Partial/canary deployment of v2.0.0 to seed.MachineId only (SpecificMachineIds set -> does not cover whole environment).
            var t2 = await builder.CreateServerTaskAsync();
            t2.ProjectId = seed.ProjectId;
            t2.EnvironmentId = seed.EnvironmentId;
            t2.CompletedTime = DateTimeOffset.UtcNow.AddMinutes(-5);
            var d2 = await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, v2.Id, t2.Id, seed.ChannelId);
            d2.ProcessSnapshotId = processSnapshot.Id;
            d2.VariableSetSnapshotId = varSnapshot.Id;
            d2.DeployedToMachineIds = $"[{seed.MachineId}]";
            d2.Json = System.Text.Json.JsonSerializer.Serialize(new { ReleaseId = v2.Id, EnvironmentId = seed.EnvironmentId, SpecificMachineIds = new[] { seed.MachineId.ToString() } });
            await builder.CreateDeploymentCompletionAsync(d2.Id, completedTime: t2.CompletedTime);
            await db.SaveChangesAsync();
            return (m2.Id, v1.Id, v2.Id);
        });

        var definition = new ProjectTriggerDefinition(seed.ProjectId, 1, ProjectTriggerTypes.DeploymentTarget,
            ProjectTriggerActions.AutoDeploy, $$"""{"schemaVersion":1,"environmentIds":[{{seed.EnvironmentId}}],"shouldRedeploy":false}""");
        var run = new ProjectTriggerRun { ObservedAt = DateTimeOffset.UtcNow };

        await Run<SquidDbContext, IDeploymentTargetAutoDeploy>(async (db, autoDeploy) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();

            // Canary machine already has v2.0.0 (completed after v1.0.0 baseline) -> must NOT be downgraded to v1.0.0.
            var canaryPlan = new TriggerActionPlan
            {
                EnvironmentId = seed.EnvironmentId,
                MachineAvailabilityEventId = 100,
                SpecificMachineIds = [seed.MachineId]
            };
            var canaryResult = await autoDeploy.PrepareAsync(definition, run, canaryPlan, default);
            canaryResult.ShouldNotBeNull();
            canaryResult.Wait.ShouldBeFalse();
            canaryResult.Reason.ShouldContain("more recent successful deployment");

            // Second machine never got v1 or v2 -> still catches up to v1.0.0 baseline.
            var freshPlan = new TriggerActionPlan
            {
                EnvironmentId = seed.EnvironmentId,
                MachineAvailabilityEventId = 101,
                SpecificMachineIds = [m2Id]
            };
            var freshResult = await autoDeploy.PrepareAsync(definition, run, freshPlan, default);
            freshResult.ShouldBeNull();
            freshPlan.ReleaseId.ShouldBe(v1Id);
            freshPlan.ReleaseId.ShouldNotBe(v2Id);

            await tx.CommitAsync();
        });
    }

    [Fact]
    public async Task ScheduledDeployment_WithPausedDeploymentOfSameRelease_SkipsDuplicateQueueing()
    {
        var seed = await SeedProjectAsync();
        var releaseId = await Run<SquidDbContext, int>(async db =>
        {
            var builder = new TestDataBuilder(new EfRepository(db), db);
            var release = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0.0");
            var task = await builder.CreateServerTaskAsync(state: TaskState.Paused);
            task.ProjectId = seed.ProjectId;
            task.EnvironmentId = seed.EnvironmentId;
            await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, release.Id, task.Id, seed.ChannelId);
            await db.SaveChangesAsync();
            return release.Id;
        });

        await Run<ITriggerActionDataProvider, ScheduledDeploymentTriggerHandler>(async (data, handler) =>
        {
            (await data.HasActiveDeploymentAsync(1, seed.ProjectId, seed.EnvironmentId, releaseId, default)).ShouldBeTrue();

            var definition = new ProjectTriggerDefinition(seed.ProjectId, 1, ProjectTriggerTypes.Scheduled,
                ProjectTriggerActions.DeployLatestReleaseToEnvironment,
                $$"""{"schemaVersion":1,"channelId":{{seed.ChannelId}},"destinationEnvironmentId":{{seed.EnvironmentId}},"shouldRedeploy":true,"timeZoneId":"UTC","schedule":{"type":"CronExpression","expression":"0 * * * * *"} }""");
            var due = DateTimeOffset.Parse("2026-12-07T08:00:00Z", System.Globalization.CultureInfo.InvariantCulture);

            var eval = await handler.EvaluateAsync(definition, new TriggerObservation("schedule", "{}", due) { WindowStart = due.AddSeconds(-1) }, null, default);

            var occurrence = eval.Occurrences.Single();
            occurrence.Action.ShouldBeNull();
            occurrence.SkipReason.ShouldContain("already active");
        });
    }

    [Fact]
    public async Task ReEnablingDisabledProject_ResetsScheduledTriggerState_SoMissedScheduleDoesNotCatchUp()
    {
        var seed = await SeedProjectAsync();
        var thirtyDaysAgo = DateTimeOffset.UtcNow.AddDays(-30);
        var configJson = $$"""{"schemaVersion":1,"channelId":{{seed.ChannelId}},"destinationEnvironmentId":{{seed.EnvironmentId}},"timeZoneId":"UTC","schedule":{"type":"Daily","daysOfWeek":["Monday","Tuesday","Wednesday","Thursday","Friday","Saturday","Sunday"],"interval":"Once","startTime":"02:00"} }""";

        var triggerId = await Run<SquidDbContext, int>(async db =>
        {
            var project = await db.Set<Project>().SingleAsync(p => p.Id == seed.ProjectId);
            project.IsDisabled = true;
            var trigger = new ProjectTrigger
            {
                SpaceId = 1,
                ProjectId = seed.ProjectId,
                Name = "Nightly",
                TriggerType = ProjectTriggerTypes.Scheduled,
                ActionType = ProjectTriggerActions.DeployLatestReleaseToEnvironment,
                ConfigurationJson = configJson,
                IsDisabled = false,
                IsDeleted = false,
                Revision = 1,
                ExecutionRevision = 1,
                ExecutionUserId = 1
            };
            db.Add(trigger);
            await db.SaveChangesAsync();

            db.Add(new ProjectTriggerState
            {
                TriggerId = trigger.Id,
                SourceKey = "schedule",
                Cursor = thirtyDaysAgo.ToString("O"),
                NextDueAt = thirtyDaysAgo,
                LastCheckedAt = thirtyDaysAgo,
                LastOutcome = "Checked"
            });
            await db.SaveChangesAsync();
            return trigger.Id;
        });

        var beforeReEnable = DateTimeOffset.UtcNow;

        await Run<SquidDbContext, IProjectService>(async (db, projectService) =>
        {
            var project = await db.Set<Project>().AsNoTracking().SingleAsync(p => p.Id == seed.ProjectId);
            await projectService.UpdateProjectAsync(new UpdateProjectCommand
            {
                Id = project.Id,
                Project = new CreateOrUpdateProjectModel
                {
                    SpaceId = project.SpaceId,
                    Name = project.Name,
                    Slug = project.Slug,
                    ProjectGroupId = project.ProjectGroupId,
                    LifecycleId = project.LifecycleId,
                    Json = project.Json,
                    IsDisabled = false
                }
            }, default);
        });

        await Run<SquidDbContext, ScheduledDeploymentTriggerHandler>(async (db, handler) =>
        {
            var state = await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync(s => s.TriggerId == triggerId);
            state.NextDueAt.ShouldNotBeNull();
            state.NextDueAt.Value.ShouldBeGreaterThan(beforeReEnable);
            DateTimeOffset.Parse(state.Cursor).ShouldBeGreaterThanOrEqualTo(beforeReEnable);

            var definition = new ProjectTriggerDefinition(seed.ProjectId, 1, ProjectTriggerTypes.Scheduled,
                ProjectTriggerActions.DeployLatestReleaseToEnvironment, configJson);
            var eval = await handler.EvaluateAsync(definition, new TriggerObservation("schedule", "{}", DateTimeOffset.UtcNow), state.Cursor, default);
            eval.Occurrences.ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task FutureScheduledPendingAndImportedOctopusTasks_AreExcludedFromActiveDeploymentChecks()
    {
        var seed = await SeedProjectAsync();
        var (releaseId, machine2Id) = await Run<SquidDbContext, (int, int)>(async db =>
        {
            var builder = new TestDataBuilder(new EfRepository(db), db);
            var m2 = await builder.CreateMachineAsync(seed.EnvironmentId, "web-2", "web-2", """{"CommunicationStyle":"KubernetesApi"}""");
            m2.HealthStatus = MachineHealthStatus.Healthy;

            var release = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0.0");
            var project = await db.Set<Project>().SingleAsync(p => p.Id == seed.ProjectId);
            var snapshots = CurrentScope.Resolve<IDeploymentSnapshotService>();
            var processSnapshot = await snapshots.SnapshotProcessFromIdAsync(project.DeploymentProcessId);
            var varSnapshot = await snapshots.SnapshotVariableSetFromIdsAsync([project.VariableSetId]);

            // Successful baseline deployment on seed.MachineId.
            var baselineTask = await builder.CreateServerTaskAsync();
            baselineTask.ProjectId = seed.ProjectId;
            baselineTask.EnvironmentId = seed.EnvironmentId;
            baselineTask.CompletedTime = DateTimeOffset.UtcNow.AddMinutes(-10);
            var baselineDep = await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, release.Id, baselineTask.Id, seed.ChannelId);
            baselineDep.ProcessSnapshotId = processSnapshot.Id;
            baselineDep.VariableSetSnapshotId = varSnapshot.Id;
            baselineDep.DeployedToMachineIds = $"[{seed.MachineId}]";
            baselineDep.Json = System.Text.Json.JsonSerializer.Serialize(new { ReleaseId = release.Id, EnvironmentId = seed.EnvironmentId });
            await builder.CreateDeploymentCompletionAsync(baselineDep.Id, completedTime: baselineTask.CompletedTime);

            // 1) Future-scheduled Pending deployment (QueueTime 7 days in the future).
            var futureTask = await builder.CreateServerTaskAsync(state: TaskState.Pending);
            futureTask.ProjectId = seed.ProjectId;
            futureTask.EnvironmentId = seed.EnvironmentId;
            futureTask.QueueTime = DateTimeOffset.UtcNow.AddDays(7);
            await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, release.Id, futureTask.Id, seed.ChannelId);

            // 2) Imported Octopus Executing task (never executes on Squid).
            var importedTask = await builder.CreateServerTaskAsync(state: TaskState.Executing);
            importedTask.ProjectId = seed.ProjectId;
            importedTask.EnvironmentId = seed.EnvironmentId;
            await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, release.Id, importedTask.Id, seed.ChannelId);
            db.Add(new OctopusImportSourceMap
            {
                SpaceId = 1,
                SourceType = nameof(OctopusResourceKind.ServerTask),
                SourceId = "ServerTasks-999",
                DestinationId = importedTask.Id,
                OutcomeState = OctopusImportSourceMapQueries.CreatedOutcome,
                Fingerprint = "fp",
                DetailFingerprint = "dfp",
                CreatedDate = DateTimeOffset.UtcNow,
                LastModifiedDate = DateTimeOffset.UtcNow
            });

            await db.SaveChangesAsync();
            return (release.Id, m2.Id);
        });

        await Run<SquidDbContext, ITriggerActionDataProvider, IDeploymentTargetAutoDeploy>(async (db, data, autoDeploy) =>
        {
            (await data.HasActiveDeploymentAsync(1, seed.ProjectId, seed.EnvironmentId, releaseId, default)).ShouldBeFalse();

            var definition = new ProjectTriggerDefinition(seed.ProjectId, 1, ProjectTriggerTypes.DeploymentTarget,
                ProjectTriggerActions.AutoDeploy, $$"""{"schemaVersion":1,"environmentIds":[{{seed.EnvironmentId}}],"shouldRedeploy":false}""");
            var plan = new TriggerActionPlan
            {
                EnvironmentId = seed.EnvironmentId,
                MachineAvailabilityEventId = 200,
                SpecificMachineIds = [machine2Id]
            };

            await using var tx = await db.Database.BeginTransactionAsync();
            var decision = await autoDeploy.PrepareAsync(definition, new ProjectTriggerRun { ObservedAt = DateTimeOffset.UtcNow }, plan, default);
            decision.ShouldBeNull();
            plan.ReleaseId.ShouldBe(releaseId);
            await tx.CommitAsync();
        });
    }

    [Fact]
    public async Task LegacyImportedVersioningStrategy_RejectsByDefaultAndAllowsExplicitUseDefaultReleaseVersioning()
    {
        var seed = await SeedProjectAsync();
        await Run<SquidDbContext>(async db =>
        {
            var project = await db.Set<Project>().SingleAsync(p => p.Id == seed.ProjectId);
            project.Json = """{"deploymentSettings":{"hasVersioningStrategy":true}}""";
            await db.SaveChangesAsync();
        });

        var rejectedDefinition = new ProjectTriggerDefinition(seed.ProjectId, 1, ProjectTriggerTypes.ExternalFeed,
            ProjectTriggerActions.CreateRelease, """{"schemaVersion":1}""");
        var ex = await Should.ThrowAsync<TriggerActionRejectedException>(() =>
            ExecuteAsync(rejectedDefinition, new TriggerActionPlan { ChannelId = seed.ChannelId }));
        ex.Message.ShouldContain("useDefaultReleaseVersioning");

        var optInDefinition = new ProjectTriggerDefinition(seed.ProjectId, 1, ProjectTriggerTypes.ExternalFeed,
            ProjectTriggerActions.CreateRelease, """{"schemaVersion":1,"useDefaultReleaseVersioning":true}""");
        var result = await ExecuteAsync(optInDefinition, new TriggerActionPlan { ChannelId = seed.ChannelId });
        result.ReleaseId.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task DeletingReferencedEnvironmentOrChannel_ShrinksAutoDeployOrBlocksWithConflict()
    {
        var seed = await SeedProjectAsync();
        var (env2Id, autoDeployTriggerId) = await Run<SquidDbContext, (int, int)>(async db =>
        {
            var builder = new TestDataBuilder(new EfRepository(db), db);
            var env2 = await builder.CreateEnvironmentAsync("Staging");
            var autoTrigger = new ProjectTrigger
            {
                SpaceId = 1,
                ProjectId = seed.ProjectId,
                Name = "Auto Deploy",
                TriggerType = ProjectTriggerTypes.DeploymentTarget,
                ActionType = ProjectTriggerActions.AutoDeploy,
                ConfigurationJson = $$"""{"schemaVersion":1,"environmentIds":[{{seed.EnvironmentId}},{{env2.Id}}],"shouldRedeploy":false}""",
                Revision = 1,
                ExecutionRevision = 1,
                ExecutionUserId = 1
            };
            db.Add(autoTrigger);
            await db.SaveChangesAsync();
            return (env2.Id, autoTrigger.Id);
        });

        // Deleting one of two auto-deploy environments succeeds and shrinks environmentIds to [seed.EnvironmentId].
        await Run<IEnvironmentService>(svc => svc.DeleteEnvironmentsAsync(new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [env2Id] }, default));

        await Run<SquidDbContext>(async db =>
        {
            var trigger = await db.Set<ProjectTrigger>().AsNoTracking().SingleAsync(t => t.Id == autoDeployTriggerId);
            var config = DeploymentTargetTriggerHandler.ReadConfiguration(trigger.ConfigurationJson);
            config.EnvironmentIds.ShouldBe([seed.EnvironmentId]);
            trigger.Revision.ShouldBe(2);
            trigger.ExecutionRevision.ShouldBe(1);
        });

        // Deleting the last remaining auto-deploy environment must be blocked with 409 conflict instead of widening to all environments.
        await Should.ThrowAsync<ProjectTriggerResourceInUseConflictException>(() =>
            Run<IEnvironmentService>(svc => svc.DeleteEnvironmentsAsync(new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [seed.EnvironmentId] }, default)));

        // A scheduled trigger referencing the environment and channel blocks deleting either resource with 409 conflict.
        await Run<SquidDbContext>(async db =>
        {
            var auto = await db.Set<ProjectTrigger>().SingleAsync(t => t.Id == autoDeployTriggerId);
            auto.IsDeleted = true;
            db.Add(new ProjectTrigger
            {
                SpaceId = 1,
                ProjectId = seed.ProjectId,
                Name = "Scheduled",
                TriggerType = ProjectTriggerTypes.Scheduled,
                ActionType = ProjectTriggerActions.DeployLatestReleaseToEnvironment,
                ConfigurationJson = $$"""{"schemaVersion":1,"channelId":{{seed.ChannelId}},"destinationEnvironmentId":{{seed.EnvironmentId}},"timeZoneId":"UTC","schedule":{"type":"CronExpression","expression":"0 0 2 * * *"} }""",
                Revision = 1,
                ExecutionRevision = 1,
                ExecutionUserId = 1
            });
            await db.SaveChangesAsync();
        });

        await Should.ThrowAsync<ProjectTriggerResourceInUseConflictException>(() =>
            Run<IEnvironmentService>(svc => svc.DeleteEnvironmentsAsync(new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [seed.EnvironmentId] }, default)));

        await Should.ThrowAsync<ProjectTriggerResourceInUseConflictException>(() =>
            Run<IChannelService>(svc => svc.DeleteChannelsAsync(new DeleteChannelsCommand { SpaceId = 1, Ids = [seed.ChannelId] }, default)));
    }

    [Fact]
    public async Task TriggerRunRetention_PurgesOldTerminalRuns_ButPreservesFailedRunsLinkedToNonTerminalTasks()
    {
        var seed = await SeedProjectAsync();
        var oldTime = DateTimeOffset.UtcNow.AddDays(-35);
        var recentTime = DateTimeOffset.UtcNow.AddDays(-5);

        var (expiredSkippedId, expiredCompletedTaskRunId, expiredOrphanFailedId, recentDispatchedId, oldReleaseRunId, latestReleaseRunId, releaseId, createReleaseTriggerId) =
            await Run<SquidDbContext, (long, long, long, long, long, long, int, int)>(async db =>
            {
                var builder = new TestDataBuilder(new EfRepository(db), db);
                var release = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "1.0.0");
                var olderCreatedRelease = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "6.0.0");
                olderCreatedRelease.CreatedDate = oldTime.AddDays(-5);
                var latestCreatedRelease = await builder.CreateReleaseAsync(seed.ProjectId, seed.ChannelId, "7.0.0");
                latestCreatedRelease.CreatedDate = oldTime;

                var trigger = new ProjectTrigger
                {
                    SpaceId = 1,
                    ProjectId = seed.ProjectId,
                    Name = "Retention Test",
                    TriggerType = ProjectTriggerTypes.Scheduled,
                    ActionType = ProjectTriggerActions.DeployLatestReleaseToEnvironment,
                    ConfigurationJson = "{}",
                    Revision = 1,
                    ExecutionRevision = 1,
                    ExecutionUserId = 1
                };
                var releaseTrigger = new ProjectTrigger
                {
                    SpaceId = 1,
                    ProjectId = seed.ProjectId,
                    Name = "Release Retention Test",
                    TriggerType = ProjectTriggerTypes.ExternalFeed,
                    ActionType = ProjectTriggerActions.CreateRelease,
                    ConfigurationJson = "{}",
                    Revision = 1,
                    ExecutionRevision = 1,
                    ExecutionUserId = 1
                };
                db.AddRange(trigger, releaseTrigger);
                await db.SaveChangesAsync();

                var doneTask = await builder.CreateServerTaskAsync(state: TaskState.Success);
                doneTask.ProjectId = seed.ProjectId;
                doneTask.EnvironmentId = seed.EnvironmentId;

                var orphanTask = await builder.CreateServerTaskAsync(state: TaskState.Pending);
                orphanTask.ProjectId = seed.ProjectId;
                orphanTask.EnvironmentId = seed.EnvironmentId;
                orphanTask.JobId = null;
                var orphanDep = await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, release.Id, orphanTask.Id, seed.ChannelId);
                await db.SaveChangesAsync();

                ProjectTriggerRun MakeRun(ProjectTrigger owner, string key, string status, DateTimeOffset? completedAt, int? taskId = null, int? deploymentId = null, int? relId = null) => new()
                {
                    TriggerId = owner.Id,
                    TriggerType = owner.TriggerType,
                    ActionType = owner.ActionType,
                    Revision = 1,
                    ExecutionUserId = 1,
                    ObservedAt = completedAt ?? recentTime,
                    NextAttemptAt = completedAt ?? recentTime,
                    CompletedAt = completedAt,
                    Status = status,
                    ConfigurationJson = "{}",
                    OccurrenceKey = key,
                    SourceKey = "schedule",
                    EvidenceJson = "{}",
                    ActionPlanJson = "{}",
                    TaskId = taskId,
                    DeploymentId = deploymentId,
                    ReleaseId = relId
                };

                var expiredSkipped = MakeRun(trigger, "old-skipped", ProjectTriggerRunStatuses.Skipped, oldTime);
                var expiredDone = MakeRun(trigger, "old-done", ProjectTriggerRunStatuses.Dispatched, oldTime, doneTask.Id);
                var expiredOrphan = MakeRun(trigger, "old-orphan", ProjectTriggerRunStatuses.Failed, oldTime, orphanTask.Id, orphanDep.Id);
                var recentDispatched = MakeRun(trigger, "recent-dispatched", ProjectTriggerRunStatuses.Dispatched, recentTime, doneTask.Id);
                var olderReleaseRun = MakeRun(releaseTrigger, "old-rel-6", ProjectTriggerRunStatuses.ReleaseCreated, oldTime.AddDays(-5), relId: olderCreatedRelease.Id);
                var latestReleaseRun = MakeRun(releaseTrigger, "old-rel-7", ProjectTriggerRunStatuses.ReleaseCreated, oldTime, relId: latestCreatedRelease.Id);

                db.AddRange(expiredSkipped, expiredDone, expiredOrphan, recentDispatched, olderReleaseRun, latestReleaseRun);
                await db.SaveChangesAsync();

                return (expiredSkipped.Id, expiredDone.Id, expiredOrphan.Id, recentDispatched.Id, olderReleaseRun.Id, latestReleaseRun.Id, release.Id, releaseTrigger.Id);
            });

        var deleted = await Run<IProjectTriggerRunRetention, int>(r => r.PurgeExpiredRunsAsync(default));
        deleted.ShouldBe(3);

        await Run<SquidDbContext, ITriggerActionDataProvider, Squid.Core.Services.ProjectTriggers.Management.IProjectTriggerDataProvider>(async (db, data, triggerData) =>
        {
            var remainingIds = await db.Set<ProjectTriggerRun>().AsNoTracking().Select(r => r.Id).ToListAsync();
            remainingIds.ShouldNotContain(expiredSkippedId);
            remainingIds.ShouldNotContain(expiredCompletedTaskRunId);
            remainingIds.ShouldNotContain(oldReleaseRunId);
            remainingIds.ShouldContain(expiredOrphanFailedId);
            remainingIds.ShouldContain(recentDispatchedId);
            remainingIds.ShouldContain(latestReleaseRunId);

            // Because the Failed run for the unqueued orphan Pending task was preserved, it still does NOT block active deployment checks.
            (await data.HasActiveDeploymentAsync(1, seed.ProjectId, seed.EnvironmentId, releaseId, default)).ShouldBeFalse();

            // Because the latest ReleaseCreated run per trigger was preserved, ApplyLastReleaseAsync still reports 7.0.0.
            var dto = new ProjectTriggerDto { Id = createReleaseTriggerId, ProjectId = seed.ProjectId, SpaceId = 1 };
            await triggerData.ApplyLastReleaseAsync(dto, default);
            dto.LastReleaseVersion.ShouldBe("7.0.0");
        });
    }

    [Fact]
    public async Task AvailabilityTriggerSqlFiltersEventCategoriesCaseInsensitively_AndDrainProcessesMoreThan32Events()
    {
        var seed = await SeedProjectAsync();
        var (defaultTriggerId, createdOnlyTriggerId) = await Run<SquidDbContext, (int, int)>(async db =>
        {
            var defaultTrigger = new ProjectTrigger
            {
                SpaceId = 1,
                ProjectId = seed.ProjectId,
                Name = "Default Categories",
                TriggerType = ProjectTriggerTypes.DeploymentTarget,
                ActionType = ProjectTriggerActions.AutoDeploy,
                ConfigurationJson = """{"schemaVersion":1}""",
                Revision = 1,
                ExecutionRevision = 1,
                ExecutionUserId = 1
            };
            var createdOnlyTrigger = new ProjectTrigger
            {
                SpaceId = 1,
                ProjectId = seed.ProjectId,
                Name = "PascalCase EventCategories",
                TriggerType = ProjectTriggerTypes.DeploymentTarget,
                ActionType = ProjectTriggerActions.AutoDeploy,
                ConfigurationJson = """{"schemaVersion":1,"EventCategories":["MachineCreated"]}""",
                Revision = 1,
                ExecutionRevision = 1,
                ExecutionUserId = 1
            };
            db.AddRange(defaultTrigger, createdOnlyTrigger);
            await db.SaveChangesAsync();

            var builder = new TestDataBuilder(new EfRepository(db), db);
            // Insert a disabled/Unknown machine -> fires MachineCreated ONLY (not MachineEnabled / Healthy).
            var m = await builder.CreateMachineAsync(seed.EnvironmentId, "new-box", "web", """{"CommunicationStyle":"KubernetesApi"}""");
            m.IsDisabled = true;
            m.HealthStatus = MachineHealthStatus.Unknown;
            await db.SaveChangesAsync();

            // Transition to Unavailable -> matches neither trigger.
            m.HealthStatus = MachineHealthStatus.Unavailable;
            await db.SaveChangesAsync();

            return (defaultTrigger.Id, createdOnlyTrigger.Id);
        });

        await Run<SquidDbContext>(async db =>
        {
            var defaultEvents = await db.Database.SqlQuery<int>(
                $"SELECT count(*)::int AS \"Value\" FROM project_trigger_deployment_target_event WHERE trigger_id = {defaultTriggerId}").SingleAsync();
            var createdOnlyEvents = await db.Database.SqlQuery<int>(
                $"SELECT count(*)::int AS \"Value\" FROM project_trigger_deployment_target_event WHERE trigger_id = {createdOnlyTriggerId}").SingleAsync();

            defaultEvents.ShouldBe(0);
            createdOnlyEvents.ShouldBe(1);

            // Seed 40 queued availability events (> MaxBatchSize 32) and verify DrainAsync drains all of them in one call.
            const string evidenceJson = """{"eventType":"MachineBecameAvailable","machineId":1,"spaceId":1,"environmentIds":"[]"}""";
            for (var i = 0; i < 40; i++)
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO project_trigger_deployment_target_event (trigger_id, execution_revision, occurred_at, evidence_json, next_attempt_at, attempts)
                    VALUES ({defaultTriggerId}, 1, now(), {evidenceJson}::jsonb, now() - interval '1 second', 0)
                    """);
            }
        });

        var drained = await Run<IDeploymentTargetAvailabilityScanner, int>(s => s.DrainAsync(TimeSpan.FromSeconds(30), default));
        drained.ShouldBe(41);

        await Run<SquidDbContext>(async db =>
        {
            var remaining = await db.Database.SqlQuery<int>(
                $"SELECT count(*)::int AS \"Value\" FROM project_trigger_deployment_target_event").SingleAsync();
            remaining.ShouldBe(0);
        });
    }

    private Task<(int ActorId, int FeedId)> SeedFeedPackageAsync() => Run<SquidDbContext, (int, int)>(async db =>
    {
        var actor = new UserAccount { UserName = "operator", NormalizedUserName = "OPERATOR", DisplayName = "Operator", PasswordHash = "" };
        var role = new UserRole { Name = "Feed reader" };
        var team = new Team { Name = "Release operators", SpaceId = 1 };
        var feed = new ExternalFeed { SpaceId = 1, Name = "Packages", Slug = "packages", FeedType = "NuGet", FeedUri = "https://example.invalid/packages" };
        db.AddRange(actor, role, team, feed);
        await db.SaveChangesAsync();
        db.AddRange(new TeamMember { TeamId = team.Id, UserId = actor.Id },
            new ScopedUserRole { SpaceId = 1, TeamId = team.Id, UserRoleId = role.Id },
            new UserRolePermission { UserRoleId = role.Id, Permission = nameof(Permission.FeedView) });
        var action = await db.Set<DeploymentAction>().SingleAsync();
        var builder = new TestDataBuilder(new EfRepository(db), db);
        await builder.CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.PackageFeedId, feed.Id.ToString()), (SpecialVariables.Action.PackageId, "web"));
        return (actor.Id, feed.Id);
    });

    private sealed record Actor(int UserId) : ICurrentUser
    {
        public int? Id => UserId;
        public string Name => "Release operator";
        public bool IsInternal => false;
    }

    private Task<int> SeedSuccessAsync(Seed seed, int release, DateTimeOffset? at = null) => Run<SquidDbContext, int>(async db =>
    {
        var builder = new TestDataBuilder(new EfRepository(db), db);
        var task = await builder.CreateServerTaskAsync();
        task.ProjectId = seed.ProjectId;
        task.EnvironmentId = seed.EnvironmentId;
        var deployment = await builder.CreateDeploymentAsync(seed.ProjectId, seed.EnvironmentId, release, task.Id, seed.ChannelId);
        await builder.CreateDeploymentCompletionAsync(deployment.Id, completedTime: at);
        return deployment.Id;
    });

    private async Task<TriggerActionResult> ExecuteAsync(ProjectTriggerDefinition definition, TriggerActionPlan plan)
    {
        await using var scope = CurrentScope.BeginLifetimeScope();
        var db = scope.Resolve<SquidDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var result = await scope.Resolve<ITriggerBusinessActions>().ExecuteAsync(definition, definition.ActionType, plan, default);
        await transaction.CommitAsync();
        return result;
    }

    private async Task<Seed> SeedProjectAsync()
    {
        await using var scope = CurrentScope.BeginLifetimeScope();
        var db = scope.Resolve<SquidDbContext>();
        var builder = new TestDataBuilder(scope.Resolve<IRepository>(), db);
        var lifecycle = await builder.CreateLifecycleAsync();
        var env = await builder.CreateEnvironmentAsync("Test");
        await builder.CreateLifecyclePhaseAsync(lifecycle.Id, env.Id);
        var variableSet = await builder.CreateVariableSetAsync();
        var project = await builder.CreateProjectAsync(variableSet.Id, 0, 1, lifecycle.Id);
        var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id);
        var process = await builder.CreateDeploymentProcessAsync();
        process.ProjectId = project.Id;
        await builder.UpdateProjectProcessIdAsync(project, process.Id);
        await builder.UpdateVariableSetOwnerAsync(variableSet, project.Id);
        var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Web");
        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Deploy");
        await builder.CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.ScriptBody, "echo ready"));
        var machine = await builder.CreateMachineAsync(env.Id, "web", "web", """{"CommunicationStyle":"KubernetesApi"}""");
        machine.HealthStatus = MachineHealthStatus.Healthy;
        await db.SaveChangesAsync();
        return new Seed(project.Id, channel.Id, env.Id, machine.Id);
    }

    private sealed record Seed(int ProjectId, int ChannelId, int EnvironmentId, int MachineId)
    {
        public ProjectTriggerDefinition Definition(string action) => new(ProjectId, 1, "Test", action, "{}");
    }
}
