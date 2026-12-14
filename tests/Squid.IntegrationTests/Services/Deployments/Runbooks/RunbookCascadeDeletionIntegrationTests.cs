using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Spaces;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Commands.Spaces;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Spaces;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.IntegrationTests.Services.Deployments.Runbooks;

public class RunbookCascadeDeletionIntegrationTests : IntegrationTestBase<RunbookCascadeDeletionIntegrationTests>
{
    public RunbookCascadeDeletionIntegrationTests()
        : base("_runbook_cascade_delete_", "squid_it_runbook_cascade_delete_20261214")
    {
    }

    [Fact]
    public async Task ProjectDelete_BlocksOnActiveRun_AndDeletesAtomicallyWhenTerminal()
    {
        var (project, env) = await SeedProjectAndEnvironmentAsync(spaceId: 1, "proj-cascade");
        var (runbook, snapshotId) = await CreateAndPublishRunbookAsync(project, "Project Cascade Runbook");
        var taskId = await SeedRunAsync(runbook, snapshotId, env.Id, TaskState.Executing);

        await Run<IProjectService>(async projects =>
        {
            var ex = await Should.ThrowAsync<RunbookConflictException>(() =>
                projects.DeleteProjectsAsync(new DeleteProjectsCommand { SpaceId = project.SpaceId, Ids = [project.Id] }, CancellationToken.None));

            ex.Code.ShouldBe("runbook.active_run_exists");
        });

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<SquidProject>().AnyAsync(p => p.Id == project.Id)).ShouldBeTrue();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == runbook.Id)).ShouldBeTrue();
        });

        await Run<SquidDbContext>(db => db.Set<ServerTask>()
            .Where(t => t.Id == taskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, TaskState.Success)));

        await Run<IProjectService>(async projects =>
        {
            var result = await projects.DeleteProjectsAsync(
                new DeleteProjectsCommand { SpaceId = project.SpaceId, Ids = [project.Id] }, CancellationToken.None);
            result.Data.FailIds.ShouldBeEmpty();
        });

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<SquidProject>().AnyAsync(p => p.Id == project.Id)).ShouldBeFalse();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == runbook.Id)).ShouldBeFalse();
            (await db.Set<DeploymentProcess>().AnyAsync(p => p.Id == runbook.ProcessId)).ShouldBeFalse();
            (await db.Set<VariableSet>().AnyAsync(v => v.Id == runbook.VariableSetId)).ShouldBeFalse();
            (await db.Set<RunbookSnapshot>().AnyAsync(s => s.RunbookId == runbook.Id)).ShouldBeFalse();
            (await db.Set<RunbookRun>().AnyAsync(r => r.RunbookId == runbook.Id)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task SpaceDelete_BlocksOnActiveRun_AndDeletesAtomicallyWhenTerminal()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var space = await Run<ISpaceService, SpaceDto>(spaces =>
            spaces.CreateAsync(new CreateSpaceCommand { Name = $"Cascade Space {suffix}", Slug = $"cascade-space-{suffix}" }));

        var (project, env) = await SeedProjectAndEnvironmentAsync(space.Id, $"space-cascade-{suffix}");
        var (runbook, snapshotId) = await CreateAndPublishRunbookAsync(project, "Space Cascade Runbook");
        var taskId = await SeedRunAsync(runbook, snapshotId, env.Id, TaskState.Pending);

        await Run<ISpaceService>(async spaces =>
        {
            var ex = await Should.ThrowAsync<RunbookConflictException>(() => spaces.DeleteAsync(space.Id));
            ex.Code.ShouldBe("runbook.active_run_exists");
        });

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Squid.Core.Persistence.Entities.Deployments.Space>().AnyAsync(s => s.Id == space.Id)).ShouldBeTrue();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == runbook.Id)).ShouldBeTrue();
        });

        await Run<SquidDbContext>(db => db.Set<ServerTask>()
            .Where(t => t.Id == taskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, TaskState.Failed)));

        await Run<ISpaceService>(spaces => spaces.DeleteAsync(space.Id));

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<Squid.Core.Persistence.Entities.Deployments.Space>().AnyAsync(s => s.Id == space.Id)).ShouldBeFalse();
            (await db.Set<Runbook>().AnyAsync(r => r.Id == runbook.Id)).ShouldBeFalse();
            (await db.Set<DeploymentProcess>().AnyAsync(p => p.Id == runbook.ProcessId)).ShouldBeFalse();
            (await db.Set<VariableSet>().AnyAsync(v => v.Id == runbook.VariableSetId)).ShouldBeFalse();
            (await db.Set<RunbookSnapshot>().AnyAsync(s => s.RunbookId == runbook.Id)).ShouldBeFalse();
            (await db.Set<RunbookRun>().AnyAsync(r => r.RunbookId == runbook.Id)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task EnvironmentDelete_BlocksOnActiveRun_BlocksOnSoleAllowedEnvWithoutLeakingName_AndPrunesMultiEnv()
    {
        var (project, envActive) = await SeedProjectAndEnvironmentAsync(spaceId: 1, "env-cascade");
        var envSole = await SeedEnvironmentAsync(spaceId: 1, $"sole-env-{Guid.NewGuid():N}");
        var envSharedA = await SeedEnvironmentAsync(spaceId: 1, $"shared-a-{Guid.NewGuid():N}");
        var envSharedB = await SeedEnvironmentAsync(spaceId: 1, $"shared-b-{Guid.NewGuid():N}");

        // 1. Active run blocks environment deletion.
        var (activeRunbook, snapshotId) = await CreateAndPublishRunbookAsync(project, "Active Env Runbook");
        var activeTaskId = await SeedRunAsync(activeRunbook, snapshotId, envActive.Id, TaskState.Executing);

        await Run<IEnvironmentService>(async environments =>
        {
            var ex = await Should.ThrowAsync<RunbookConflictException>(() =>
                environments.DeleteEnvironmentsAsync(
                    new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [envActive.Id] }, CancellationToken.None));

            ex.Code.ShouldBe("runbook.active_run_exists");
        });

        await Run<SquidDbContext>(async db =>
            (await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envActive.Id)).ShouldBeTrue());

        // Mark active run terminal so it does not interfere with later checks.
        await Run<SquidDbContext>(db => db.Set<ServerTask>()
            .Where(t => t.Id == activeTaskId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.State, TaskState.Success)));

        // 2. Sole allowed environment blocks deletion and must not leak Runbook name in message.
        const string confidentialRunbookName = "Secret-Canary-Runbook-7429";
        var soleRunbook = await CreateRunbookAsync(project, confidentialRunbookName);
        await UpdateAllowedEnvironmentsAsync(soleRunbook, [envSole.Id]);

        await Run<IEnvironmentService>(async environments =>
        {
            var ex = await Should.ThrowAsync<RunbookConflictException>(() =>
                environments.DeleteEnvironmentsAsync(
                    new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [envSole.Id] }, CancellationToken.None));

            ex.Code.ShouldBe("runbook.environment_in_use");
            ex.Message.ShouldNotContain(confidentialRunbookName);
        });

        await Run<SquidDbContext>(async db =>
            (await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envSole.Id)).ShouldBeTrue());

        // 3. Multi-environment Runbook prunes deleted environment ID while keeping remaining IDs.
        var multiRunbook = await CreateRunbookAsync(project, "Multi Env Runbook");
        await UpdateAllowedEnvironmentsAsync(multiRunbook, [envSharedA.Id, envSharedB.Id]);

        await Run<IEnvironmentService>(async environments =>
        {
            var result = await environments.DeleteEnvironmentsAsync(
                new DeleteEnvironmentsCommand { SpaceId = 1, Ids = [envSharedA.Id] }, CancellationToken.None);
            result.Data.FailIds.ShouldBeEmpty();
        });

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envSharedA.Id)).ShouldBeFalse();
            (await db.Set<DeploymentEnvironment>().AnyAsync(e => e.Id == envSharedB.Id)).ShouldBeTrue();
            var reloaded = await db.Set<Runbook>().SingleAsync(r => r.Id == multiRunbook.Id);
            reloaded.AllowedEnvironmentIds.ShouldBe([envSharedB.Id]);
        });
    }

    private async Task<(SquidProject Project, DeploymentEnvironment Environment)> SeedProjectAndEnvironmentAsync(int spaceId, string prefix)
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        SquidProject project = null;
        DeploymentEnvironment env = null;

        await Run<SquidDbContext>(async db =>
        {
            var process = new DeploymentProcess
            {
                SpaceId = spaceId,
                ProcessKind = DeploymentProcessKind.ProjectDeployment,
                OwnerId = null
            };
            db.Set<DeploymentProcess>().Add(process);
            await db.SaveChangesAsync();

            var variableSet = new VariableSet
            {
                Name = $"{prefix}-{suffix}",
                OwnerType = VariableSetOwnerType.Project,
                OwnerId = 0,
                SpaceId = spaceId,
                RelatedDocumentIds = "[]"
            };
            db.Set<VariableSet>().Add(variableSet);
            await db.SaveChangesAsync();

            project = new SquidProject
            {
                Name = $"{prefix}-{suffix}",
                Slug = $"{prefix}-{suffix}",
                DeploymentProcessId = process.Id,
                VariableSetId = variableSet.Id,
                ProjectGroupId = 1,
                LifecycleId = 1,
                AutoCreateRelease = false,
                Json = string.Empty,
                IncludedLibraryVariableSetIds = "[]",
                SpaceId = spaceId
            };
            db.Set<SquidProject>().Add(project);
            await db.SaveChangesAsync();

            process.ProjectId = project.Id;
            variableSet.OwnerId = project.Id;

            env = new DeploymentEnvironment
            {
                SpaceId = spaceId,
                Name = $"{prefix}-env-{suffix}",
                Slug = $"{prefix}-env-{suffix}"
            };
            db.Set<DeploymentEnvironment>().Add(env);
            await db.SaveChangesAsync();
        });

        return (project, env);
    }

    private async Task<DeploymentEnvironment> SeedEnvironmentAsync(int spaceId, string name)
    {
        return await Run<SquidDbContext, DeploymentEnvironment>(async db =>
        {
            var env = new DeploymentEnvironment
            {
                SpaceId = spaceId,
                Name = name,
                Slug = name.ToLowerInvariant()
            };
            db.Set<DeploymentEnvironment>().Add(env);
            await db.SaveChangesAsync();
            return env;
        });
    }

    private Task<RunbookDto> CreateRunbookAsync(SquidProject project, string name) =>
        Run<IRunbookService, RunbookDto>(service => service.CreateRunbookAsync(new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = project.Id,
                SpaceId = project.SpaceId,
                Name = name
            }
        }));

    private Task UpdateAllowedEnvironmentsAsync(RunbookDto runbook, int[] allowedEnvironmentIds) =>
        Run<IRunbookService>(service => service.UpdateRunbookAsync(new UpdateRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = runbook.ProjectId,
            SpaceId = runbook.SpaceId,
            Runbook = new UpdateRunbookModel
            {
                Name = runbook.Name,
                AllowedEnvironmentIds = allowedEnvironmentIds
            }
        }));

    private async Task<(RunbookDto Runbook, int SnapshotId)> CreateAndPublishRunbookAsync(SquidProject project, string name)
    {
        var runbook = await CreateRunbookAsync(project, name);

        await Run<SquidDbContext>(async db =>
        {
            var step = new DeploymentStep
            {
                ProcessId = runbook.ProcessId,
                StepOrder = 1,
                Name = "Inline script",
                StepType = "Action",
                Condition = "Success",
                StartTrigger = string.Empty,
                PackageRequirement = string.Empty
            };
            db.Set<DeploymentStep>().Add(step);
            await db.SaveChangesAsync();

            db.Set<DeploymentStepProperty>().Add(new DeploymentStepProperty
            {
                StepId = step.Id,
                PropertyName = SpecialVariables.Step.TargetRoles,
                PropertyValue = "web"
            });

            var action = new DeploymentAction
            {
                StepId = step.Id,
                ActionOrder = 1,
                Name = "Run script",
                ActionType = SpecialVariables.ActionTypes.Script,
                IsDisabled = false,
                IsRequired = true
            };
            db.Set<DeploymentAction>().Add(action);
            await db.SaveChangesAsync();

            db.Set<DeploymentActionProperty>().AddRange(
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = SpecialVariables.Action.ScriptSource, PropertyValue = "Inline" },
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = SpecialVariables.Action.ScriptSyntax, PropertyValue = "Bash" },
                new DeploymentActionProperty { ActionId = action.Id, PropertyName = SpecialVariables.Action.ScriptBody, PropertyValue = "echo ok" });
            await db.SaveChangesAsync();
        });

        var snapshot = await Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
            service.PublishRunbookAsync(new PublishRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = project.Id,
                SpaceId = project.SpaceId
            }));

        return (runbook, snapshot.Id);
    }

    private Task<int> SeedRunAsync(RunbookDto runbook, int snapshotId, int environmentId, string taskState) =>
        Run<SquidDbContext, int>(async db =>
        {
            var task = new ServerTask
            {
                Name = "Runbook",
                Description = $"Run {runbook.Name}",
                QueueTime = DateTimeOffset.UtcNow,
                State = taskState,
                ServerTaskType = RunbookTaskTypes.Runbook,
                SpaceId = runbook.SpaceId,
                ProjectId = runbook.ProjectId,
                EnvironmentId = environmentId,
                BusinessProcessState = taskState,
                StateOrder = 1,
                Weight = 1,
                ConcurrencyTag = $"runbook:{runbook.Id}:env-{environmentId}",
                DataVersion = Guid.NewGuid().ToByteArray()
            };
            db.Set<ServerTask>().Add(task);
            await db.SaveChangesAsync();

            var run = new RunbookRun
            {
                RunbookId = runbook.Id,
                SnapshotId = snapshotId,
                ServerTaskId = task.Id,
                ProjectId = runbook.ProjectId,
                SpaceId = runbook.SpaceId,
                EnvironmentId = environmentId,
                InitiatedBy = 1
            };
            db.Set<RunbookRun>().Add(run);
            await db.SaveChangesAsync();
            return task.Id;
        });
}
