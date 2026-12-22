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
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.IntegrationTests.Services.ProjectTriggers.Runtime;

public class GitRepositoryTriggerIntegrationTests() : IntegrationTestBase<GitRepositoryTriggerIntegrationTests>("git-trigger-runtime", "squid_test_git_trigger_runtime")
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

            var detail = await scope.Resolve<IProjectTriggerDataProvider>().DetailAsync(project, seed.TriggerId, default);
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
        _client.Setup(c => c.ReadAsync(new GitRepositoryReadRequest(Url, Branch, null, 1), BaselineCommit, It.IsAny<CancellationToken>()))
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
        .Setup(c => c.ReadAsync(new GitRepositoryReadRequest(Url, Branch, accountId, 1), previous, It.IsAny<CancellationToken>()))
        .ReturnsAsync(new GitRepositorySnapshot(commit, paths));

    private void VerifyReads(int accountChecks, params string[] previousCommits)
    {
        foreach (var previous in previousCommits)
            _client.Verify(c => c.ReadAsync(new GitRepositoryReadRequest(Url, Branch, null, 1), previous, It.IsAny<CancellationToken>()), Times.Once);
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

    private async Task<Seed> SeedAsync(int? accountId = null)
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
                Repositories = [new() { Url = Url, Branch = Branch, AccountId = accountId, IncludePaths = ["src/**"], ExcludePaths = ["src/generated/**"] }]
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
