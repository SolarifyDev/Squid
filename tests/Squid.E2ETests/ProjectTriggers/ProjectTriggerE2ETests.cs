using System.Text.Json;
using Autofac;
using Mediator.Net;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Core.Settings.Git;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Events.Deployments.Deployment;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.ProjectTriggers;
using Squid.UnitTests.Services.Git;
using Xunit;

namespace Squid.E2ETests.ProjectTriggers;

[Trait("Category", "E2E")]
public class ProjectTriggerE2ETests(ProjectTriggerE2EFixture fixture) : IClassFixture<ProjectTriggerE2EFixture>
{
    [Fact]
    public async Task EnabledGitTrigger_CreatesOneChannelReleaseAndHidesItsSummaryWhenReleaseViewIsRevoked()
    {
        var input = await SeedAsync();
        var server = new GitHttpsServer();
        await server.InitializeAsync();
        try
        {
            var repository = server.Create("web", ("src/app.cs", "first"));
            await using var scope = fixture.LifetimeScope.BeginLifetimeScope(b =>
            {
                b.RegisterInstance<ICurrentUser>(new Actor(input.UserId));
                b.RegisterInstance(new GitSourceSetting { TrustedHosts = ["localhost"] });
            });
            var db = scope.Resolve<SquidDbContext>();
            var create = new CreateProjectTriggerCommand
            {
                SpaceId = 1, ProjectId = input.ProjectId, Name = "Watch web",
                TriggerType = ProjectTriggerTypes.GitRepository, ActionType = ProjectTriggerActions.CreateRelease,
                Configuration = JsonSerializer.SerializeToElement(new
                {
                    schemaVersion = 1, channelId = input.ChannelId,
                    repositories = new[] { new { url = $"{server.Url}/web.git", branch = "main", includePaths = new[] { "src/**" } } }
                })
            };
            var result = await scope.Resolve<IMediator>().SendAsync<CreateProjectTriggerCommand, CreateProjectTriggerResponse>(create);
            var id = result.Data.Id;
            var observer = scope.Resolve<ProjectTriggerObserver>();
            Task<bool> Poll() => observer.PollAsync(id, ProjectTriggerTypes.GitRepository, "git-repositories", default);
            Task MakeDue() => db.Set<ProjectTriggerState>().Where(s => s.TriggerId == id)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.NextDueAt, DateTimeOffset.UnixEpoch));

            (await Poll()).ShouldBeTrue();
            (await db.Set<ProjectTriggerRun>().AnyAsync(r => r.TriggerId == id)).ShouldBeFalse();
            var commit = repository.Commit("update", ("src/app.cs", "changed"));
            await MakeDue();
            await Task.WhenAll(Poll(), Poll());
            await Task.WhenAll(ExecuteAsync(), ExecuteAsync());
            var run = await HistoryAsync(input, id);
            run.Status.ShouldBe(ProjectTriggerRunStatuses.ReleaseCreated, run.Reason);
            run.GitCommit.ShouldBe(commit);
            run.ExecutionUserId.ShouldBe(input.UserId);
            var release = await db.Set<Release>().SingleAsync(r => r.ProjectId == input.ProjectId);
            release.ChannelId.ShouldBe(input.ChannelId);
            release.Id.ShouldBe(run.ReleaseId.Value);
            var detail = new GetProjectTriggerRequest { SpaceId = 1, ProjectId = input.ProjectId, TriggerId = id };
            (await scope.Resolve<IProjectTriggerManagementService>().DetailAsync(detail, default)).LastReleaseVersion.ShouldBe(release.Version);

            await db.Set<UserRolePermission>().Where(p => p.UserRoleId == input.RoleId && p.Permission == nameof(Permission.ReleaseView)).ExecuteDeleteAsync();
            var restricted = await fixture.Run<IProjectTriggerManagementService, ProjectTriggerDto>(s => s.DetailAsync(detail, default),
                b => b.RegisterInstance<ICurrentUser>(new Actor(input.UserId)));
            restricted.Configuration.ShouldNotBeNull();
            restricted.LastReleaseVersion.ShouldBeNull();
            restricted.LastReleaseId.ShouldBeNull();
        }
        finally { await server.DisposeAsync(); }
    }

    [Fact]
    public async Task RenamingAReenabledScheduleBeforeItsFirstScanPreservesItsFirstDueTime()
    {
        var input = await SeedAsync();
        var id = await CreateTriggerAsync(input);
        await using var scope = fixture.LifetimeScope.BeginLifetimeScope(b => b.RegisterInstance<ICurrentUser>(new Actor(input.UserId)));
        var service = scope.Resolve<IProjectTriggerManagementService>();
        var db = scope.Resolve<SquidDbContext>();
        await service.DisableAsync(new() { ProjectId = input.ProjectId, TriggerId = id, ExpectedRevision = 1 }, default);
        await service.EnableAsync(new() { ProjectId = input.ProjectId, TriggerId = id, ExpectedRevision = 2 }, default);
        var trigger = await service.DetailAsync(new() { ProjectId = input.ProjectId, TriggerId = id }, default);
        var firstDue = DateTimeOffset.FromUnixTimeSeconds((trigger.LastModifiedDate.ToUnixTimeSeconds() / 60 + 1) * 60);
        var state = db.Set<ProjectTriggerState>().AsNoTracking().Where(s => s.TriggerId == id && s.SourceKey == "schedule");
        var initial = await state.SingleAsync();

        await service.UpdateAsync(new()
        {
            ProjectId = input.ProjectId, TriggerId = id, ExpectedRevision = 3, Name = "Renamed",
            TriggerType = trigger.TriggerType, ActionType = trigger.ActionType, Configuration = trigger.Configuration.Value
        }, default);

        var renamed = await state.SingleAsync();
        renamed.Cursor.ShouldBe(initial.Cursor);
        renamed.NextDueAt.ShouldBe(firstDue);
        renamed.LastCheckedAt.ShouldBeNull();
    }

    [Fact]
    public async Task ReplayedObservationAndDelivery_CreateOneReleaseAndDeployItOnceAsTheConfiguredUser()
    {
        var input = await SeedAsync();
        var triggerId = await CreateTriggerAsync(input);
        var initialDeliveries = fixture.Deliveries.Count;
        fixture.ExecutionCapture.Clear();

        (await Task.WhenAll(ObserveAsync(triggerId), ObserveAsync(triggerId))).Sum().ShouldBe(1);
        (await Task.WhenAll(ExecuteAsync(), ExecuteAsync())).Sum().ShouldBe(1);
        var created = await HistoryAsync(input, triggerId);
        created.Status.ShouldBe(ProjectTriggerRunStatuses.AwaitingDispatch, created.Reason);
        created.ExecutionUserId.ShouldBe(input.UserId);
        created.Revision.ShouldBe(1);
        created.ScheduledAt.ShouldNotBeNull();
        created.EnvironmentId.ShouldBe(input.EnvironmentId);
        fixture.Deliveries.Count.ShouldBe(initialDeliveries);

        await fixture.Run<IProjectTriggerWorker>(w => w.DispatchPendingAsync(10));
        var sent = await HistoryAsync(input, triggerId);
        sent.Status.ShouldBe(ProjectTriggerRunStatuses.Dispatched, sent.Reason);
        sent.TaskId.ShouldBe(created.TaskId);
        var delivery = fixture.Deliveries.Skip(initialDeliveries).Single();
        await fixture.Run<IDeploymentTaskExecutor>(delivery);
        await fixture.Run<IDeploymentTaskExecutor>(delivery);

        fixture.ExecutionCapture.CapturedRequests.Single().ScriptBody.ShouldContain("trigger-smoke");
        await fixture.Run<SquidDbContext>(async db =>
        {
            var release = await db.Set<Release>().SingleAsync(r => r.ProjectId == input.ProjectId);
            release.Id.ShouldBe(sent.ReleaseId.Value);
            release.CreatedBy.ShouldBe(input.UserId);
            release.ChannelId.ShouldBe(input.ChannelId);
            release.ProjectDeploymentProcessSnapshotId.ShouldBeGreaterThan(0);
            release.ProjectVariableSetSnapshotId.ShouldBeGreaterThan(0);
            var deployment = await db.Set<Deployment>().SingleAsync(d => d.ProjectId == input.ProjectId);
            deployment.Id.ShouldBe(sent.DeploymentId.Value);
            deployment.ReleaseId.ShouldBe(release.Id);
            deployment.DeployedBy.ShouldBe(input.UserId);
            deployment.TaskId.ShouldBe(sent.TaskId);
            var task = await db.Set<ServerTask>().SingleAsync(t => t.ProjectId == input.ProjectId);
            task.Id.ShouldBe(sent.TaskId.Value);
            task.State.ShouldBe(TaskState.Success);
        });
    }

    [Fact]
    public async Task ReplayedDelivery_WhilePaused_WaitsForExplicitResume()
    {
        var input = await SeedAsync();
        var triggerId = await CreateTriggerAsync(input);
        var initialDeliveries = fixture.Deliveries.Count;
        fixture.ExecutionCapture.Clear();
        await ObserveAsync(triggerId);
        await ExecuteAsync();
        await fixture.Run<IProjectTriggerWorker>(worker => worker.DispatchPendingAsync(10));
        var run = await HistoryAsync(input, triggerId);
        var taskId = run.TaskId.Value;
        var delivery = fixture.Deliveries.Skip(initialDeliveries).Single();
        await fixture.Run<IServerTaskDataProvider>(async tasks =>
        {
            await tasks.TransitionStateAsync(taskId, TaskState.Pending, TaskState.Executing);
            await tasks.TransitionStateAsync(taskId, TaskState.Executing, TaskState.Paused);
        });

        await fixture.Run<IDeploymentTaskExecutor>(delivery);

        fixture.ExecutionCapture.CapturedRequests.Count.ShouldBe(0);
        await fixture.Run<IServerTaskDataProvider>(async tasks =>
            (await tasks.GetServerTaskByIdNoTrackingAsync(taskId)).State.ShouldBe(TaskState.Paused));
        await fixture.Run<IServerTaskControlService>(control => control.ResumeTaskAsync(taskId));
        await fixture.Run<IDeploymentTaskExecutor>(fixture.Deliveries.Skip(initialDeliveries + 1).Single());

        fixture.ExecutionCapture.CapturedRequests.Single().ScriptBody.ShouldContain("trigger-smoke");
        await fixture.Run<IServerTaskDataProvider>(async tasks =>
            (await tasks.GetServerTaskByIdNoTrackingAsync(taskId)).State.ShouldBe(TaskState.Success));
    }

    [Fact]
    public async Task RevokingDeploymentPermissionAfterObservation_PreventsReleaseAndDeploymentCreation()
    {
        var input = await SeedAsync();
        var triggerId = await CreateTriggerAsync(input);
        (await ObserveAsync(triggerId)).ShouldBe(1);
        await fixture.Run<SquidDbContext>(db => db.Set<UserRolePermission>()
            .Where(p => p.UserRoleId == input.RoleId && p.Permission == nameof(Permission.DeploymentCreate)).ExecuteDeleteAsync());

        await ExecuteAsync();

        var run = await HistoryAsync(input, triggerId);
        run.Status.ShouldBe(ProjectTriggerRunStatuses.Failed, run.Reason);
        run.Reason.ShouldNotBeNullOrWhiteSpace();
        run.ReleaseId.ShouldBeNull();
        run.DeploymentId.ShouldBeNull();
        run.TaskId.ShouldBeNull();
        await fixture.Run<SquidDbContext>(async db =>
        {
            (await db.Set<Release>().AnyAsync(r => r.ProjectId == input.ProjectId)).ShouldBeFalse();
            (await db.Set<ServerTask>().AnyAsync(t => t.ProjectId == input.ProjectId)).ShouldBeFalse();
        });
    }

    [Theory]
    [InlineData(false, MachineHealthStatus.Healthy)]
    [InlineData(false, MachineHealthStatus.HasWarnings)]
    [InlineData(true, MachineHealthStatus.Healthy)]
    public async Task AvailableMachine_ReplaysOnlyItsBaselineActionsAndCoalescesMatchingTriggers(
        bool targetSelectionLost, MachineHealthStatus targetHealth)
    {
        var input = await SeedAsync(targetSteps: true);
        var releaseId = await CreateReleaseAsync(input, "1.0.0");

        var baseline = await fixture.Run<IDeploymentService, DeploymentCreatedEvent>(deployments =>
            deployments.CreateDeploymentAsync(new CreateDeploymentCommand
            {
                SpaceId = 1, ReleaseId = releaseId, EnvironmentId = input.EnvironmentId,
                SkipActionIds = [input.SkippedActionId], UseGuidedFailure = true
            }));

        await fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(baseline.TaskId, CancellationToken.None));
        var baselineState = await fixture.Run<IServerTaskDataProvider, string>(async tasks =>
            (await tasks.GetServerTaskByIdNoTrackingAsync(baseline.TaskId)).State);
        baselineState.ShouldBe(TaskState.Success);

        var newerReleaseId = await CreateReleaseAsync(input, "1.1.0");
        var failedDeployment = await fixture.Run<IDeploymentService, DeploymentCreatedEvent>(deployments =>
            deployments.CreateDeploymentAsync(new CreateDeploymentCommand
            {
                SpaceId = 1, ReleaseId = newerReleaseId, EnvironmentId = input.EnvironmentId
            }));
        await fixture.Run<IServerTaskDataProvider>(async tasks =>
        {
            await tasks.TransitionStateAsync(failedDeployment.TaskId, TaskState.Pending, TaskState.Executing);
            await tasks.TransitionStateAsync(failedDeployment.TaskId, TaskState.Executing, TaskState.Failed);
        });

        var unauthorizedEnvironment = 0;
        await fixture.Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var data = new TestDataBuilder(repository, unitOfWork);
            var otherEnvironment = await data.CreateEnvironmentAsync($"Unauthorized {input.ProjectId}");
            unauthorizedEnvironment = otherEnvironment.Id;
            var scopedRole = await db.Set<ScopedUserRole>().SingleAsync(role => role.UserRoleId == input.RoleId);
            db.Add(new ScopedUserRoleEnvironment { ScopedUserRoleId = scopedRole.Id, EnvironmentId = input.EnvironmentId });
            await db.SaveChangesAsync();
        });

        var first = await CreateTriggerAsync(input, "Catch up web", new DeploymentTargetTriggerConfiguration
        {
            SchemaVersion = 1, Tags = ["WEB"],
            EventCategories = targetHealth == MachineHealthStatus.HasWarnings
                ? [DeploymentTargetTriggerConfiguration.MachineFoundWithWarnings] : []
        });
        var second = await CreateTriggerAsync(input, "Also catch up web", new DeploymentTargetTriggerConfiguration
        {
            SchemaVersion = 1, EnvironmentIds = [input.EnvironmentId], Tags = ["WEB"]
        });
        var newMachine = 0;

        await fixture.Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var data = new TestDataBuilder(repository, unitOfWork);
            var machine = await data.CreateMachineAsync(input.EnvironmentId, $"web-02-{input.ProjectId}", "web", TestEndpoint);
            newMachine = machine.Id;
            machine.EnvironmentIds = JsonSerializer.Serialize(new[] { input.EnvironmentId, unauthorizedEnvironment });
            machine.HealthStatus = targetHealth;
            await db.SaveChangesAsync();
            machine.Name += "-renamed";
            await db.SaveChangesAsync();
        });
        var initialDeliveries = fixture.Deliveries.Count;
        fixture.ExecutionCapture.Clear();

        await fixture.Run<DeploymentTargetAvailabilityRecurringJob>(job => job.Execute());
        await fixture.Run<DeploymentTargetAvailabilityRecurringJob>(job => job.Execute());
        await ExecuteAsync();
        await fixture.Run<IProjectTriggerWorker>(worker => worker.DispatchPendingAsync(10));

        var runs = new[] { await HistoryAsync(input, first), await HistoryAsync(input, second) };
        var dispatched = runs.Single(run => run.Status == ProjectTriggerRunStatuses.Dispatched);
        dispatched.ReleaseId.ShouldBe(releaseId);
        dispatched.BaselineDeploymentId.ShouldBe(baseline.Deployment.Id);
        runs.ShouldAllBe(run => run.EnvironmentId == input.EnvironmentId && run.MachineId == newMachine);
        runs.Single(run => run.Status == ProjectTriggerRunStatuses.Skipped).Reason.ShouldContain("already in progress");

        var delivery = fixture.Deliveries.Skip(initialDeliveries).Single();

        if (targetSelectionLost)
        {
            await fixture.Run<SquidDbContext>(db => db.Set<Deployment>().Where(d => d.Id == dispatched.DeploymentId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(d => d.Json, "{}")));

            var exception = await Should.ThrowAsync<DeploymentTargetException>(() => fixture.Run<IDeploymentTaskExecutor>(delivery));

            exception.Message.ShouldContain("saved machine scope or baseline");
            fixture.ExecutionCapture.CapturedRequests.ShouldBeEmpty();
            await fixture.Run<IServerTaskDataProvider>(async tasks =>
                (await tasks.GetServerTaskByIdNoTrackingAsync(dispatched.TaskId.Value)).State.ShouldBe(TaskState.Failed));
            return;
        }

        await fixture.Run<IDeploymentTaskExecutor>(delivery);

        var request = fixture.ExecutionCapture.CapturedRequests.ShouldHaveSingleItem();
        request.Machine.Id.ShouldBe(newMachine);
        request.ScriptBody.ShouldContain("trigger-smoke");
        await fixture.Run<SquidDbContext>(async db =>
        {
            var deployment = await db.Set<Deployment>().SingleAsync(d => d.Id == dispatched.DeploymentId);
            var original = await db.Set<Deployment>().SingleAsync(d => d.Id == baseline.Deployment.Id);
            deployment.MachineId.ShouldBe(newMachine);
            deployment.ProcessSnapshotId.ShouldBe(original.ProcessSnapshotId);
            deployment.VariableSetSnapshotId.ShouldBe(original.VariableSetSnapshotId);
            JsonSerializer.Deserialize<List<int>>(deployment.DeployedToMachineIds).ShouldBe([newMachine]);
            (await db.Set<ServerTask>().SingleAsync(t => t.Id == dispatched.TaskId)).State.ShouldBe(TaskState.Success);
        });

        var progression = await fixture.Run<IProjectService, GetProjectProgressionResponse>(service =>
            service.GetProjectProgressionAsync(new GetProjectProgressionRequest { ProjectId = input.ProjectId }, CancellationToken.None));
        var current = progression.Data.Releases.SelectMany(release => release.Deployments[input.EnvironmentId])
            .Single(deployment => deployment.IsCurrent);
        current.DeploymentId.ShouldBe(failedDeployment.Deployment.Id);
    }

    private Task<int> CreateReleaseAsync(TriggerInput input, string version)
        => fixture.Run<IReleaseService, int>(async releases =>
            (await releases.CreateReleaseAsync(new CreateReleaseCommand
            {
                SpaceId = 1, ProjectId = input.ProjectId, ChannelId = input.ChannelId, Version = version
            })).Release.Id);

    private async Task<int> ObserveAsync(int id)
    {
        var created = await fixture.Run<SquidDbContext, DateTimeOffset>(db => db.Set<ProjectTrigger>()
            .Where(t => t.Id == id).Select(t => t.CreatedDate).SingleAsync());
        var due = DateTimeOffset.FromUnixTimeSeconds((created.ToUnixTimeSeconds() / 60 + 1) * 60);
        return await fixture.Run<IProjectTriggerObserver, int>(o => o.ObserveAsync(id, new TriggerObservation("schedule", "{}", due)));
    }

    private Task<int> ExecuteAsync() => fixture.Run<IProjectTriggerWorker, int>(w => w.ExecutePendingAsync(10));

    private async Task<int> CreateTriggerAsync(
        TriggerInput input, string name = "Release and deploy", DeploymentTargetTriggerConfiguration targetConfiguration = null)
    {
        var command = new CreateProjectTriggerCommand
        {
            SpaceId = 1, ProjectId = input.ProjectId, Name = name,
            TriggerType = targetConfiguration != null ? ProjectTriggerTypes.DeploymentTarget : ProjectTriggerTypes.Scheduled,
            ActionType = targetConfiguration != null ? ProjectTriggerActions.AutoDeploy : ProjectTriggerActions.DeployNewRelease,
            Configuration = targetConfiguration != null
                ? JsonSerializer.SerializeToElement(targetConfiguration)
                : JsonSerializer.SerializeToElement(new
                {
                    schemaVersion = 1, channelId = input.ChannelId, destinationEnvironmentId = input.EnvironmentId,
                    timeZoneId = "UTC", schedule = new { type = "CronExpression", expression = "0 * * * * *" }
                })
        };
        var response = await fixture.Run<IMediator, CreateProjectTriggerResponse>(
            m => m.SendAsync<CreateProjectTriggerCommand, CreateProjectTriggerResponse>(command),
            b => b.RegisterInstance<ICurrentUser>(new Actor(input.UserId)));

        response.Data.ExecutionUserId.ShouldBe(input.UserId);
        return response.Data.Id;
    }

    private async Task<ProjectTriggerRunDto> HistoryAsync(TriggerInput input, int id)
    {
        var history = await fixture.Run<IMediator, GetProjectTriggerHistoryResponse>(m =>
            m.RequestAsync<GetProjectTriggerHistoryRequest, GetProjectTriggerHistoryResponse>(
                new GetProjectTriggerHistoryRequest { SpaceId = 1, ProjectId = input.ProjectId, TriggerId = id }),
            b => b.RegisterInstance<ICurrentUser>(new Actor(input.UserId)));

        history.Data.TotalCount.ShouldBe(1);
        return history.Data.Items.Single();
    }

    private async Task<TriggerInput> SeedAsync(bool targetSteps = false)
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        await using var scope = fixture.LifetimeScope.BeginLifetimeScope();
        var db = scope.Resolve<SquidDbContext>();
        var data = new TestDataBuilder(scope.Resolve<IRepository>(), scope.Resolve<IUnitOfWork>());
        if (!await db.Set<Space>().AnyAsync(s => s.Id == 1))
        {
            db.Add(new Space { Id = 1, Name = "Default", Slug = "default", IsDefault = true });
            await db.SaveChangesAsync();
        }

        var environment = await data.CreateEnvironmentAsync($"Target {suffix}");
        var lifecycle = await data.CreateLifecycleAsync($"Lifecycle {suffix}");
        await data.CreateLifecyclePhaseAsync(lifecycle.Id, environment.Id);
        var process = await data.CreateDeploymentProcessAsync();
        var variables = await data.CreateVariableSetAsync();
        var group = await data.CreateProjectGroupAsync($"Group {suffix}");
        var project = await data.CreateProjectAsync(variables.Id, process.Id, group.Id, lifecycle.Id, $"Project {suffix}");
        process.ProjectId = project.Id;
        await db.SaveChangesAsync();
        await data.UpdateVariableSetOwnerAsync(variables, project.Id);
        var step = await data.CreateDeploymentStepAsync(process.Id, 1, "Smoke test");
        await data.CreateStepPropertiesAsync(step.Id, targetSteps
            ? (SpecialVariables.Step.TargetRoles, "web")
            : (SpecialVariables.Step.RunOnServer, "true"));
        var action = await data.CreateDeploymentActionAsync(step.Id, 1, "Run smoke test", actionType: "Squid.Script");
        await data.CreateActionPropertiesAsync(action.Id, (SpecialVariables.Action.ScriptBody, "echo trigger-smoke"),
            (SpecialVariables.Action.ScriptSyntax, "Bash"));
        var skippedActionId = 0;

        if (targetSteps)
        {
            var skipped = await data.CreateDeploymentActionAsync(step.Id, 2, "Manually skipped");
            await data.CreateActionPropertiesAsync(skipped.Id, (SpecialVariables.Action.ScriptBody, "echo skipped-web"),
                (SpecialVariables.Action.ScriptSyntax, "Bash"));
            skippedActionId = skipped.Id;

            var databaseStep = await data.CreateDeploymentStepAsync(process.Id, 2, "Database step");
            await data.CreateStepPropertiesAsync(databaseStep.Id, (SpecialVariables.Step.TargetRoles, "db"));
            var databaseAction = await data.CreateDeploymentActionAsync(databaseStep.Id, 1, "Run database script");
            await data.CreateActionPropertiesAsync(databaseAction.Id, (SpecialVariables.Action.ScriptBody, "echo database-step"),
                (SpecialVariables.Action.ScriptSyntax, "Bash"));

            var web = await data.CreateMachineAsync(environment.Id, $"web-01-{suffix}", "web", TestEndpoint);
            var database = await data.CreateMachineAsync(environment.Id, $"db-01-{suffix}", "db", TestEndpoint);
            web.HealthStatus = MachineHealthStatus.Healthy;
            database.HealthStatus = MachineHealthStatus.Healthy;
            await db.SaveChangesAsync();
        }

        var channel = await db.Set<Channel>().SingleAsync(c => c.ProjectId == project.Id && c.IsDefault);
        var (userId, roleId) = await GrantPermissionsAsync(db, suffix);

        return new(project.Id, channel.Id, environment.Id, userId, roleId, skippedActionId);
    }

    private static async Task<(int User, int Role)> GrantPermissionsAsync(SquidDbContext db, string name)
    {
        var user = new UserAccount { UserName = name, NormalizedUserName = name.ToUpperInvariant(), DisplayName = name, PasswordHash = "" };
        var team = new Team { Name = name, SpaceId = 1 };
        var role = new UserRole { Name = name };
        db.AddRange(user, team, role);
        await db.SaveChangesAsync();
        db.AddRange(new TeamMember { TeamId = team.Id, UserId = user.Id },
            new ScopedUserRole { TeamId = team.Id, SpaceId = 1, UserRoleId = role.Id });
        var permissions = new[] { Permission.ProjectView, Permission.ProjectEdit, Permission.ReleaseCreate,
            Permission.ReleaseView, Permission.DeploymentCreate, Permission.DeploymentView, Permission.EnvironmentView };
        db.AddRange(permissions.Select(p => new UserRolePermission { UserRoleId = role.Id, Permission = p.ToString() }));
        await db.SaveChangesAsync();

        return (user.Id, role.Id);
    }

    private const string TestEndpoint = """
        {"CommunicationStyle":"KubernetesApi","ClusterUrl":"https://localhost:6443","Namespace":"default","UsePodServiceAccount":true}
        """;

    private sealed record TriggerInput(int ProjectId, int ChannelId, int EnvironmentId, int UserId, int RoleId, int SkippedActionId);

    private sealed class Actor(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"trigger-author-{id}";
        public bool IsInternal => false;
    }
}
