using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Core.Settings.Git;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.UnitTests.Services.Git;

namespace Squid.IntegrationTests.Services.ProjectTriggers.Runtime;

[Collection(GitHttpsServerCollection.Name)]
public class GitRepositoryTriggerIntegrationTests(GitHttpsServer server) : IntegrationTestBase<GitRepositoryTriggerIntegrationTests>("git-trigger-runtime", "squid_test_git_trigger_runtime")
{
    private const int Owner = 71;
    private const string Url = "https://example.invalid/team/web.git";
    private const string Branch = "main";
    private static readonly string BaselineCommit = new('a', 40);
    private static readonly string ChangedCommit = new('b', 40);
    private static readonly string RepositoryKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Url + "\n" + Branch))).ToLowerInvariant();
    private readonly Mock<IGitRepositoryClient> _client = new(MockBehavior.Strict);
    private readonly Mock<IProjectTriggerAccess> _access = new();
    private readonly TestClock _clock = new();
    private bool _useHttpsServer;

    [Fact]
    public async Task OverlappingScansClaimEachGitTriggerOnceAndDoNotBlockHealthyPeers()
    {
        var slow = await SeedAsync();
        var healthy = await SeedAsync(repositories: [new() { Url = Url, Branch = "healthy" }]);
        var blocked = new TaskCompletionSource<GitRepositorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checkedPeer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Branch == Branch), null, It.IsAny<CancellationToken>()))
            .Callback(() => started.TrySetResult()).Returns(blocked.Task);
        _client.Setup(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Branch == "healthy"), null, It.IsAny<CancellationToken>()))
            .Callback(() => checkedPeer.TrySetResult()).ReturnsAsync(new GitRepositorySnapshot(BaselineCommit, false));

        var first = PollAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var scans = new[] { first, PollAsync(), PollAsync() };
        try
        {
            await checkedPeer.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await Task.WhenAll(scans.Skip(1)).WaitAsync(TimeSpan.FromSeconds(5));
            first.IsCompleted.ShouldBeFalse();
        }
        finally
        {
            blocked.TrySetResult(new GitRepositorySnapshot(BaselineCommit, false));
            await Task.WhenAll(scans);
        }

        (await Task.WhenAll(scans)).Sum().ShouldBe(2);
        _client.Verify(c => c.ReadAsync(It.IsAny<GitRepositoryReadRequest>(), null, It.IsAny<CancellationToken>()), Times.Exactly(2));
        await Run<SquidDbContext>(async db =>
        {
            var states = await db.Set<ProjectTriggerState>().AsNoTracking().ToListAsync();
            states.Select(s => s.TriggerId).ShouldBe(new[] { slow.TriggerId, healthy.TriggerId }, ignoreOrder: true);
            states.ShouldAllBe(s => s.NextDueAt == _clock.GetUtcNow().AddMinutes(3));
        });
    }

    [Fact]
    public async Task ExpiredGitPollCannotOverwriteTheNewOwnersCursor()
    {
        await SeedAsync();
        var blocked = new TaskCompletionSource<GitRepositorySnapshot>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Setup(c => c.ReadAsync(It.IsAny<GitRepositoryReadRequest>(), null, It.IsAny<CancellationToken>()))
            .Callback(() => started.TrySetResult()).Returns(blocked.Task);

        var first = PollAsync();
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            _clock.Advance();
            _clock.Advance();
            _client.Setup(c => c.ReadAsync(It.IsAny<GitRepositoryReadRequest>(), null, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new GitRepositorySnapshot(ChangedCommit, false));
            (await PollAsync()).ShouldBe(1);
        }
        finally
        {
            blocked.TrySetResult(new GitRepositorySnapshot(BaselineCommit, false));
            await first;
        }

        (await first).ShouldBe(0);
        await Run<SquidDbContext>(async db =>
        {
            AssertCursor(await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync(), ChangedCommit);
            (await db.Set<ProjectTriggerRun>().AnyAsync()).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task LargeDiffMatchesOnlyIncludedPathsAndDoesNotBlockTheNextCommit()
    {
        _useHttpsServer = true;
        var name = $"large-{Guid.NewGuid():N}";
        var repository = server.Create(name, ("first", "initial"));
        var url = $"{server.Url}/{name}.git";
        await SeedAsync(repositories:
        [
            new() { Url = url, Branch = Branch, IncludePaths = ["src/**"] },
            new() { Url = url, Branch = "all" },
            new() { Url = url, Branch = "late", IncludePaths = ["zzz/**"] }
        ]);
        repository.Git("branch", "all");
        repository.Git("branch", "late");
        (await PollAsync()).ShouldBe(1);

        var padding = new string('x', 210);
        var large = repository.Commit("large", Enumerable.Range(0, 5000)
            .Select(i => ($"docs/{padding}{i}.txt", "same content")).Append(("zzz/late.cs", "after limit")).ToArray());
        repository.Git("branch", "-f", "all", large);
        repository.Git("branch", "-f", "late", large);
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        await Run<SquidDbContext>(async db =>
        {
            var state = await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync();
            JsonSerializer.Deserialize<Dictionary<string, string>>(state.Cursor).Values.ShouldAllBe(commit => commit == large);
            (await db.Set<ProjectTriggerRun>().CountAsync(r => r.Status == ProjectTriggerRunStatuses.Pending)).ShouldBe(2);
            (await db.Set<ProjectTriggerRun>().CountAsync(r => r.Status == ProjectTriggerRunStatuses.Skipped)).ShouldBe(1);
        });

        var next = repository.Commit("small", ("src/changed.cs", "after"));
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        await Run<SquidDbContext>(async db =>
        {
            var runs = await db.Set<ProjectTriggerRun>().Where(r => r.Status == ProjectTriggerRunStatuses.Pending).ToListAsync();
            runs.Count.ShouldBe(3);
            runs.ShouldContain(r => r.OccurrenceKey.EndsWith(next));
        });
    }

    [Fact]
    public async Task RealGit_IndependentRepositoriesPreserveTheFailedHeadAndRecoverWithoutDuplicateReleases()
    {
        _useHttpsServer = true;
        var name = $"web-{Guid.NewGuid():N}";
        var url = $"{server.Url}/{name}.git";
        var repository = server.Create(name, ("src/web.cs", "first"));
        var initial = repository.Git("rev-parse", "HEAD");
        repository.Git("branch", "other");
        var seed = await SeedAsync(repositories:
        [
            new() { Url = url, Branch = "other" },
            new() { Url = url, Branch = "main", IncludePaths = ["src/**"], ExcludePaths = ["src/generated/**"] }
        ]);
        (await PollAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(0);

        repository.Git("branch", "-D", "other");
        repository.Commit("generated", ("src/generated/api.cs", "generated"));
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(0);

        var head = repository.Commit("change", ("src/web.cs", "second"));
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(1);
        await Run<SquidDbContext>(async db =>
        {
            var state = await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync();
            state.LastOutcome.ShouldContain("Repository #1");
            JsonSerializer.Deserialize<Dictionary<string, string>>(state.Cursor).Values.ShouldBe(new[] { initial, head }, ignoreOrder: true);
            var release = await db.Set<Release>().SingleAsync();
            release.ProjectId.ShouldBe(seed.ProjectId);
            release.ChannelId.ShouldBe(seed.ChannelId);
            var skipped = await db.Set<ProjectTriggerRun>().SingleAsync(r => r.Status == ProjectTriggerRunStatuses.Skipped);
            skipped.Reason.ShouldContain("path filters");
        });

        repository.Git("branch", "other", head);
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(1);
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(0);
        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Release>().CountAsync()).ShouldBe(2);
            var runs = await db.Set<ProjectTriggerRun>().Where(r => r.Status == ProjectTriggerRunStatuses.ReleaseCreated).ToListAsync();
            runs.Select(r => JsonDocument.Parse(r.EvidenceJson).RootElement.GetProperty("branch").GetString())
                .ShouldBe(new[] { "main", "other" }, ignoreOrder: true);
        });
    }

    [Fact]
    public async Task LastReleaseUsesReleaseCreationOrderAndRequiresReleaseView()
    {
        var seed = await SeedAsync();
        SetupRead(null, BaselineCommit, []);
        await PollAsync();
        var previous = BaselineCommit;
        foreach (var commit in new[] { ChangedCommit, new string('c', 40) })
        {
            SetupRead(previous, commit, ["src/web.cs"]);
            _clock.Advance();
            (await PollAsync()).ShouldBe(1);
            (await ExecuteAsync()).ShouldBe(1);
            previous = commit;
        }

        await using var scope = OpenScope();
        var db = scope.Resolve<SquidDbContext>();
        var project = await db.Set<Project>().SingleAsync();
        var releases = await db.Set<Release>().OrderBy(r => r.Id).ToListAsync();
        var latest = releases.Last();
        // Model an earlier observation completing after a later observation.
        await db.Set<ProjectTriggerRun>().Where(r => r.ReleaseId == latest.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.ObservedAt, _clock.GetUtcNow().AddDays(-1)));
        _access.Setup(a => a.EnsureProjectAsync(It.IsAny<int>(), project.Id, null, Permission.ProjectView, default)).ReturnsAsync(project);
        var management = scope.Resolve<IProjectTriggerManagementService>();
        Task<ProjectTriggerDto> Detail() => management.DetailAsync(new() { ProjectId = project.Id, TriggerId = seed.TriggerId }, default);
        var restricted = await Detail();
        restricted.Configuration.ShouldNotBeNull();
        restricted.LastReleaseId.ShouldBeNull();
        restricted.LastReleaseVersion.ShouldBeNull();
        restricted.LastReleaseCreatedAt.ShouldBeNull();

        _access.Setup(a => a.CanViewReleasesAsync(It.IsAny<int>(), project, default)).ReturnsAsync(true);
        (await Detail()).LastReleaseId.ShouldBe(latest.Id);
        await db.Set<Release>().Where(r => r.Id == latest.Id).ExecuteDeleteAsync();
        (await Detail()).LastReleaseId.ShouldBe(releases.First().Id);
    }

    [Fact]
    public async Task MatchingCommit_PersistsRunCreatesRealChannelReleaseAndExposesGitHistoryWithoutDuplicates()
    {
        var seed = await SeedAsync();
        SetupRead(null, BaselineCommit, []);
        (await PollAsync()).ShouldBe(1);
        await AssertBaselineAsync(seed);

        SetupRead(BaselineCommit, ChangedCommit, ["src/web/app.cs"]);
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        await InScopeAsync(async scope =>
        {
            var db = scope.Resolve<SquidDbContext>();
            var run = await db.Set<ProjectTriggerRun>().AsNoTracking().SingleAsync();
            run.Status.ShouldBe(ProjectTriggerRunStatuses.Pending);
            run.TriggerId.ShouldBe(seed.TriggerId);
            run.ExecutionUserId.ShouldBe(Owner);
            run.OccurrenceKey.ShouldBe($"git:{RepositoryKey}:{ChangedCommit}");
            JsonSerializer.Deserialize<TriggerActionPlan>(run.ActionPlanJson).ChannelId.ShouldBe(seed.ChannelId);
            (await db.Set<Release>().CountAsync()).ShouldBe(0);
            AssertCursor(await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync(), ChangedCommit);
        });

        (await ExecuteAsync()).ShouldBe(1);
        await InScopeAsync(async scope =>
        {
            var db = scope.Resolve<SquidDbContext>();
            var run = await db.Set<ProjectTriggerRun>().AsNoTracking().SingleAsync();
            run.Status.ShouldBe(ProjectTriggerRunStatuses.ReleaseCreated);
            run.Attempts.ShouldBe(1);
            run.CompletedAt.ShouldBe(_clock.GetUtcNow());
            var release = await db.Set<Release>().AsNoTracking().SingleAsync();
            (release.Id, release.ProjectId, release.ChannelId, release.SpaceId).ShouldBe((run.ReleaseId.Value, seed.ProjectId, seed.ChannelId, 1));
            release.Version.ShouldBe("1.0.0");
            release.ProjectDeploymentProcessSnapshotId.ShouldBeGreaterThan(0);
            release.ProjectVariableSetSnapshotId.ShouldBeGreaterThan(0);
            (await db.Set<DeploymentProcessSnapshot>().SingleAsync()).Id.ShouldBe(release.ProjectDeploymentProcessSnapshotId);
            (await db.Set<VariableSetSnapshot>().SingleAsync()).Id.ShouldBe(release.ProjectVariableSetSnapshotId);
            (await db.Set<Deployment>().AnyAsync()).ShouldBeFalse();
            var project = await db.Set<Project>().AsNoTracking().SingleAsync();
            var history = await scope.Resolve<IProjectTriggerDataProvider>().HistoryAsync(project, seed.TriggerId, 0, 10,
                (model, evidence, plan) =>
                {
                    if (scope.Resolve<IProjectTriggerRegistry>().TryResolve(model.TriggerType, model.ActionType, out var handler))
                        handler.EnrichHistoryItem(model, evidence, plan);
                }, default);
            history.TotalCount.ShouldBe(1);
            var entry = history.Items.Single();
            entry.GitBranch.ShouldBe(Branch);
            entry.GitCommit.ShouldBe(ChangedCommit);
            entry.GitRepositoryKey.ShouldBe(RepositoryKey);
            entry.GitRepositoryUrl.ShouldBe(Url);
            entry.ReleaseId.ShouldBe(release.Id);
            entry.Status.ShouldBe(ProjectTriggerRunStatuses.ReleaseCreated);

            var data = scope.Resolve<IProjectTriggerDataProvider>();
            var detail = await data.DetailAsync(project, seed.TriggerId, default);
            await data.ApplyLastReleaseAsync(detail.Model, default);
            detail.Model.ChannelId.ShouldBe(seed.ChannelId);
            detail.Model.ChannelName.ShouldBe("Git releases");
            var list = await scope.Resolve<IProjectTriggerDataProvider>().ListAsync(project, 0, 10, default);
            list.Items.Single().ChannelId.ShouldBe(seed.ChannelId);
            detail.Model.LastReleaseId.ShouldBe(release.Id);
            detail.Model.LastReleaseVersion.ShouldBe("1.0.0");
            detail.Model.LastReleaseCreatedAt.ShouldNotBeNull();
        });

        SetupRead(ChangedCommit, ChangedCommit, []);
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(0);
        await InScopeAsync(async scope =>
        {
            var db = scope.Resolve<SquidDbContext>();
            (await db.Set<ProjectTriggerRun>().CountAsync()).ShouldBe(1);
            (await db.Set<Release>().CountAsync()).ShouldBe(1);
            AssertCursor(await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync(), ChangedCommit);
        });
        VerifyReads(1, null, BaselineCommit, ChangedCommit);
    }

    [Theory]
    [InlineData("docs/readme.md")]
    [InlineData("src/generated/client.cs")]
    public async Task NonmatchingCommit_PersistsSkippedHistoryAndAdvancesCursorWithoutRelease(string path)
    {
        var seed = await SeedAsync();
        SetupRead(null, BaselineCommit, []);
        (await PollAsync()).ShouldBe(1);
        SetupRead(BaselineCommit, ChangedCommit, [path]);
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        (await ExecuteAsync()).ShouldBe(0);
        await InScopeAsync(async scope =>
        {
            var db = scope.Resolve<SquidDbContext>();
            var run = await db.Set<ProjectTriggerRun>().AsNoTracking().SingleAsync();
            run.Status.ShouldBe(ProjectTriggerRunStatuses.Skipped);
            run.Reason.ShouldBe("No changed file matched the path filters.");
            run.ReleaseId.ShouldBeNull();
            (await db.Set<Release>().AnyAsync()).ShouldBeFalse();
            AssertCursor(await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync(), ChangedCommit);
            var project = await db.Set<Project>().SingleAsync();
            var history = await scope.Resolve<IProjectTriggerDataProvider>().HistoryAsync(project, seed.TriggerId, 0, 10,
                (model, evidence, plan) =>
                {
                    if (scope.Resolve<IProjectTriggerRegistry>().TryResolve(model.TriggerType, model.ActionType, out var handler))
                        handler.EnrichHistoryItem(model, evidence, plan);
                }, default);
            history.Items.Single().GitBranch.ShouldBe(Branch);
            history.Items.Single().GitCommit.ShouldBe(ChangedCommit);
        });
        VerifyReads(0, null, BaselineCommit);
    }

    [Fact]
    public async Task DisabledTrigger_IsNotPolledAgainAndPreservesBaseline()
    {
        var seed = await SeedAsync();
        SetupRead(null, BaselineCommit, []);
        (await PollAsync()).ShouldBe(1);
        await AssertBaselineAsync(seed);
        await Run<SquidDbContext>(db => db.Set<ProjectTrigger>().Where(t => t.Id == seed.TriggerId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.IsDisabled, true)));
        _clock.Advance();
        (await PollAsync()).ShouldBe(0);
        (await ExecuteAsync()).ShouldBe(0);
        await AssertBaselineAsync(seed);
        VerifyReads(0, (string)null);
    }

    [Fact]
    public async Task GitReadFailure_SavesTheSafeReasonAndLeavesTheCursorIntact()
    {
        await SeedAsync();
        SetupRead(null, BaselineCommit, []);
        (await PollAsync()).ShouldBe(1);

        var error = new GitSourceException(GitSourceErrorKind.ReferenceNotFound);
        _client.Setup(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Url == Url && r.Branch == Branch && r.AccountId == null && r.SpaceId == 1), BaselineCommit, It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

        _clock.Advance();
        (await PollAsync()).ShouldBe(1);
        await InScopeAsync(async scope =>
        {
            var db = scope.Resolve<SquidDbContext>();
            var state = await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync();

            state.LastOutcome.ShouldBe(error.Message);
            AssertCursor(state, BaselineCommit);
            (await db.Set<ProjectTriggerRun>().AnyAsync()).ShouldBeFalse();
            (await db.Set<Release>().AnyAsync()).ShouldBeFalse();
        });
        VerifyReads(0, null, BaselineCommit);
    }

    [Fact]
    public async Task GitCredentialFailure_DuringExecutionRecordsTheReasonWithoutCreatingRelease()
    {
        const int accountId = 7;
        await SeedAsync(accountId);
        SetupRead(null, BaselineCommit, [], accountId);
        (await PollAsync()).ShouldBe(1);

        SetupRead(BaselineCommit, ChangedCommit, ["src/web/app.cs"], accountId);
        _clock.Advance();
        (await PollAsync()).ShouldBe(1);

        var error = new GitSourceException(GitSourceErrorKind.AccountUnusable);
        var request = new GitRepositoryReadRequest(Url, Branch, accountId, 1);
        _client.Setup(c => c.ValidateAsync(request, It.IsAny<CancellationToken>()))
            .ThrowsAsync(error);

        (await ExecuteAsync()).ShouldBe(1);
        await InScopeAsync(async scope =>
        {
            var db = scope.Resolve<SquidDbContext>();
            var run = await db.Set<ProjectTriggerRun>().AsNoTracking().SingleAsync();

            run.Status.ShouldBe(ProjectTriggerRunStatuses.Failed);
            run.Reason.ShouldBe(error.Message);
            run.ReleaseId.ShouldBeNull();
            (await db.Set<Release>().AnyAsync()).ShouldBeFalse();
        });
        _client.Verify(c => c.ValidateAsync(request, It.IsAny<CancellationToken>()), Times.Once);
    }

    private ILifetimeScope OpenScope() => CurrentScope.BeginLifetimeScope(builder =>
    {
        if (_useHttpsServer)
            builder.RegisterInstance(new GitSourceSetting { TrustedHosts = ["localhost"] });
        else
            builder.RegisterInstance(_client.Object).As<IGitRepositoryClient>();
        builder.RegisterInstance(_access.Object).As<IProjectTriggerAccess>();
        builder.RegisterInstance<TimeProvider>(_clock);
    });

    private async Task InScopeAsync(Func<ILifetimeScope, Task> action)
    {
        await using var scope = OpenScope();
        await action(scope);
    }

    private async Task<int> PollAsync()
    {
        await using var scope = OpenScope();
        return await scope.Resolve<IProjectTriggerDueScanner>().ScanDueAsync(10);
    }

    private async Task<int> ExecuteAsync()
    {
        await using var scope = OpenScope();
        return await scope.Resolve<IProjectTriggerWorker>().ExecutePendingAsync(10);
    }

    private void SetupRead(string previous, string commit, string[] paths, int? accountId = null) => _client
        .Setup(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Url == Url && r.Branch == Branch && r.AccountId == accountId && r.SpaceId == 1), previous, It.IsAny<CancellationToken>()))
        .ReturnsAsync((GitRepositoryReadRequest request, string _, CancellationToken _) =>
                new GitRepositorySnapshot(commit, request.MatchPath == null ? paths.Length > 0 : paths.Any(request.MatchPath)));

    private void VerifyReads(int accountChecks, params string[] previousCommits)
    {
        foreach (var previous in previousCommits)
            _client.Verify(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Url == Url && r.Branch == Branch && r.AccountId == null && r.SpaceId == 1), previous, It.IsAny<CancellationToken>()), Times.Once);
        _client.Verify(c => c.ValidateAsync(new GitRepositoryReadRequest(Url, Branch, null, 1), It.IsAny<CancellationToken>()), Times.Exactly(accountChecks));
        _client.VerifyNoOtherCalls();
    }

    private Task AssertBaselineAsync(Seed seed) => InScopeAsync(async scope =>
    {
        var db = scope.Resolve<SquidDbContext>();
        var state = await db.Set<ProjectTriggerState>().AsNoTracking().SingleAsync();
        state.TriggerId.ShouldBe(seed.TriggerId);
        state.LastOutcome.ShouldBe("Git repository baseline recorded.");
        AssertCursor(state, BaselineCommit);
        (await db.Set<ProjectTriggerRun>().AnyAsync()).ShouldBeFalse();
        (await db.Set<Release>().AnyAsync()).ShouldBeFalse();
        (await db.Set<DeploymentProcessSnapshot>().AnyAsync()).ShouldBeFalse();
    });

    private static void AssertCursor(ProjectTriggerState state, string commit)
    {
        state.SourceKey.ShouldBe("git-repositories");
        JsonSerializer.Deserialize<Dictionary<string, string>>(state.Cursor).ShouldBe(new Dictionary<string, string> { [RepositoryKey] = commit });
    }

    private async Task<Seed> SeedAsync(int? accountId = null, GitRepositoryTriggerRepository[] repositories = null)
    {
        _client.Setup(c => c.ValidateAsync(new GitRepositoryReadRequest(Url, Branch, accountId, 1), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        await using var scope = OpenScope();
        var handlers = scope.Resolve<IEnumerable<IProjectTriggerHandler>>().Where(h => h.TriggerType == ProjectTriggerTypes.GitRepository).ToList();
        handlers.Count.ShouldBe(1);
        handlers.Single().ShouldBeOfType<GitRepositoryTriggerHandler>();
        scope.Resolve<IEnumerable<IProjectTriggerPollingSource>>().Count(s => s.TriggerType == ProjectTriggerTypes.GitRepository).ShouldBe(1);
        scope.Resolve<ITriggerBusinessActions>().ShouldBeOfType<TriggerBusinessActions>();
        scope.Resolve<IReleaseService>().ShouldBeOfType<ReleaseService>();
        var db = scope.Resolve<SquidDbContext>();
        var builder = new TestDataBuilder(scope.Resolve<IRepository>(), db);
        var lifecycle = await builder.CreateLifecycleAsync();
        var variables = await builder.CreateVariableSetAsync();
        var project = await builder.CreateProjectAsync(variables.Id, 0, 1, lifecycle.Id);
        var channel = await builder.CreateChannelAsync(project.Id, lifecycle.Id, "Git releases");
        var process = await builder.CreateDeploymentProcessAsync();
        process.ProjectId = project.Id;
        await builder.UpdateProjectProcessIdAsync(project, process.Id);
        await builder.UpdateVariableSetOwnerAsync(variables, project.Id);
        var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Web");
        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Deploy");
        await builder.CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.ScriptBody, "echo ready"));
        var trigger = new ProjectTrigger
        {
            ProjectId = project.Id, SpaceId = 1, Name = "Git web", Description = "", ExecutionUserId = Owner,
            TriggerType = ProjectTriggerTypes.GitRepository, ActionType = ProjectTriggerActions.CreateRelease,
            ConfigurationJson = JsonSerializer.Serialize(new GitRepositoryTriggerConfiguration
            {
                ChannelId = channel.Id,
                Repositories = repositories ?? [new() { Url = Url, Branch = Branch, AccountId = accountId, IncludePaths = ["src/**"], ExcludePaths = ["src/generated/**"] }]
            }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase })
        };
        db.Add(trigger);
        await db.SaveChangesAsync();
        return new Seed(trigger.Id, project.Id, channel.Id);
    }

    private sealed record Seed(int TriggerId, int ProjectId, int ChannelId);

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 1, 4, 10, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance() => _now += TimeSpan.FromMinutes(3);
    }
}
