using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.Variables.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Requests.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Variable;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// Exercises the real mediator authorization pipeline for Runbook
/// commands and the shared process/step commands. The tests intentionally
/// avoid controller endpoints: chapter 4 covers message permissions,
/// persisted-context authorization, and audit; chapter 5 owns API routing.
/// </summary>
[Collection("RunbookAuthorization")]
public class RunbookAuthorizationIntegrationTests : IntegrationTestBase<RunbookAuthorizationIntegrationTests>
{
    private const int ViewerUserId = 4101;
    private const int EditorUserId = 4102;
    private const int ProcessEditorUserId = 4103;
    private const int ScopedViewerUserId = 4104;
    private const int VariableScopedUserId = 4105;
    private const int UnprivilegedUserId = 4106;
    private static readonly Guid TestTopic = Guid.NewGuid();

    public RunbookAuthorizationIntegrationTests()
        : base(
            $"runbook_authorization_{TestTopic:N}",
            $"squid_it_runbook_authorization_{TestTopic:N}")
    {
    }

    [Fact]
    public async Task RunbookView_CanReadButCannotMutate()
    {
        var fixture = await SeedFixtureAsync();
        await AssignPermissionsAsync(
            ViewerUserId,
            fixture.Project,
            Permission.RunbookView);

        await Run<IMediator>(
            async mediator =>
            {
                var detail = await mediator.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                    new GetRunbookRequest
                    {
                        Id = fixture.Runbook.Id,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId
                    });

                detail.Data.Id.ShouldBe(fixture.Runbook.Id);

                var exception = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.SendAsync<UpdateRunbookCommand, UpdateRunbookResponse>(
                        new UpdateRunbookCommand
                        {
                            Id = fixture.Runbook.Id,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId,
                            Runbook = new UpdateRunbookModel { Name = "Viewer mutation" }
                        }));

                exception.Permission.ShouldBe(Permission.RunbookEdit);
            },
            CurrentUser(ViewerUserId));

        await AssertRunbookNameAsync(fixture.Runbook.Id, "Persisted Runbook");
    }

    [Fact]
    public async Task RunbookEdit_CanMutateRunbookButCannotMutateProjectDeploymentProcess()
    {
        var fixture = await SeedFixtureAsync();
        await AssignPermissionsAsync(
            EditorUserId,
            fixture.Project,
            Permission.RunbookView,
            Permission.RunbookEdit);

        await Run<IMediator>(
            async mediator =>
            {
                await mediator.SendAsync<UpdateRunbookCommand, UpdateRunbookResponse>(
                    new UpdateRunbookCommand
                    {
                        Id = fixture.Runbook.Id,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId,
                        Runbook = new UpdateRunbookModel { Name = "Editor mutation" }
                    });

                await mediator.SendAsync<UpdateDeploymentStepCommand, UpdateDeploymentStepResponse>(
                    new UpdateDeploymentStepCommand
                    {
                        Id = fixture.RunbookStep.Id,
                        ProjectId = fixture.Project.Id,
                        RunbookId = fixture.Runbook.Id,
                        SpaceId = fixture.Project.SpaceId,
                        Step = ReplacementStep("Runbook editor mutation")
                    });

                var denied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.SendAsync<UpdateDeploymentStepCommand, UpdateDeploymentStepResponse>(
                        new UpdateDeploymentStepCommand
                        {
                            Id = fixture.ProjectStep.Id,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId,
                            Step = ReplacementStep("Project process mutation")
                        }));

                denied.Permission.ShouldBe(Permission.ProcessEdit);
            },
            CurrentUser(EditorUserId));

        await AssertRunbookNameAsync(fixture.Runbook.Id, "Editor mutation");
        await AssertStepNameAsync(fixture.RunbookStep.Id, "Runbook editor mutation");
        await AssertStepNameAsync(fixture.ProjectStep.Id, "Project step");
    }

    [Fact]
    public async Task ProcessEdit_CannotMutateRunbookProcess()
    {
        var fixture = await SeedFixtureAsync();
        await AssignPermissionsAsync(
            ProcessEditorUserId,
            fixture.Project,
            Permission.ProcessView,
            Permission.ProcessEdit);

        await Run<IMediator>(
            async mediator =>
            {
                var denied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.SendAsync<UpdateDeploymentStepCommand, UpdateDeploymentStepResponse>(
                        new UpdateDeploymentStepCommand
                        {
                            Id = fixture.RunbookStep.Id,
                            ProjectId = fixture.Project.Id,
                            RunbookId = fixture.Runbook.Id,
                            SpaceId = fixture.Project.SpaceId,
                            Step = ReplacementStep("Process permission mutation")
                        }));

                denied.Permission.ShouldBe(Permission.RunbookEdit);
            },
            CurrentUser(ProcessEditorUserId));

        await AssertStepNameAsync(fixture.RunbookStep.Id, "Runbook step");
    }

    [Fact]
    public async Task RunbookView_ScopedToDifferentProject_IsDeniedAndUsesPersistedOwnership()
    {
        var fixture = await SeedFixtureAsync();
        await AssignPermissionsAsync(
            ScopedViewerUserId,
            fixture.OtherProject,
            Permission.RunbookView);

        await Run<IMediator>(
            async mediator =>
            {
                var denied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                        new GetRunbookRequest
                        {
                            Id = fixture.Runbook.Id,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId
                        }));

                denied.Permission.ShouldBe(Permission.RunbookView);

                // Forging ProjectId to the caller's own project must still be denied because
                // ResourceKind.Runbook resolves the persisted Runbook ownership.
                var forgedDenied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                        new GetRunbookRequest
                        {
                            Id = fixture.Runbook.Id,
                            ProjectId = fixture.OtherProject.Id,
                            SpaceId = fixture.Project.SpaceId
                        }));

                forgedDenied.Permission.ShouldBe(Permission.RunbookView);
            },
            CurrentUser(ScopedViewerUserId));
    }

    [Fact]
    public async Task RunbookView_ForDifferentSpace_IsDenied()
    {
        var fixture = await SeedFixtureAsync();
        await AssignPermissionsAsync(
            ViewerUserId,
            fixture.Project,
            Permission.RunbookView);

        await Run<IMediator>(
            async mediator =>
            {
                var denied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                        new GetRunbookRequest
                        {
                            Id = fixture.Runbook.Id,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId + 1
                        }));

                denied.Permission.ShouldBe(Permission.RunbookView);
            },
            CurrentUser(ViewerUserId));
    }

    [Fact]
    public async Task VariableSet_CrossProjectAndRunbookOwned_AreIsolated()
    {
        var fixture = await SeedFixtureAsync();
        await AssignPermissionsAsync(
            VariableScopedUserId,
            fixture.OtherProject,
            Permission.VariableView,
            Permission.VariableEdit);

        await Run<IMediator>(
            async mediator =>
            {
                var readOtherProjectSet = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetVariableSetRequest, GetVariableSetResponse>(
                        new GetVariableSetRequest
                        {
                            Id = fixture.Project.VariableSetId,
                            SpaceId = fixture.Project.SpaceId
                        }));

                readOtherProjectSet.Permission.ShouldBe(Permission.VariableView);

                var updateOtherProjectSet = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(
                        new UpdateVariableSetCommand
                        {
                            Id = fixture.Project.VariableSetId,
                            OwnerId = fixture.Project.Id,
                            OwnerType = VariableSetOwnerType.Project,
                            SpaceId = fixture.Project.SpaceId,
                            Name = "Cross-project mutation"
                        }));

                updateOtherProjectSet.Permission.ShouldBe(Permission.VariableEdit);

                var runbookSetResponse = await mediator.RequestAsync<GetVariableSetRequest, GetVariableSetResponse>(
                    new GetVariableSetRequest
                    {
                        Id = fixture.Runbook.VariableSetId,
                        SpaceId = fixture.Project.SpaceId
                    });

                runbookSetResponse.Data.VariableSet.ShouldBeNull();

                await Should.ThrowAsync<VariableSetNotFoundException>(() =>
                    mediator.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(
                        new UpdateVariableSetCommand
                        {
                            Id = fixture.Runbook.VariableSetId,
                            OwnerId = fixture.OtherProject.Id,
                            OwnerType = VariableSetOwnerType.Project,
                            SpaceId = fixture.Project.SpaceId,
                            Name = "Runbook set mutation"
                        }));
            },
            CurrentUser(VariableScopedUserId));
    }

    [Fact]
    public async Task RunbookRunRead_EnforcesSpaceContextAndDoesNotRevealCrossSpaceExistence()
    {
        var fixture = await SeedFixtureAsync();
        var (otherSpaceId, otherSpaceRunbook, otherSpaceRun) = await SeedOtherSpaceRunAsync(fixture.Project.SpaceId + 1);

        await AssignPermissionsAsync(ViewerUserId, fixture.Project, Permission.RunbookView);

        await Run<IMediator>(
            async mediator =>
            {
                await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                        new GetRunbookRunRequest { RunId = otherSpaceRun.Id }));

                await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                        new GetRunbookRunLogsRequest { RunId = otherSpaceRun.Id }));

                await Should.ThrowAsync<ResourceNotFoundException>(() =>
                    mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                        new GetRunbookRunRequest { RunId = otherSpaceRun.Id, SpaceId = fixture.Project.SpaceId }));

                await Should.ThrowAsync<RunbookEntityNotFoundException>(() =>
                    mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                        new GetRunbookRunRequest { RunId = int.MaxValue, SpaceId = fixture.Project.SpaceId }));

                await Should.ThrowAsync<ResourceNotFoundException>(() =>
                    mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                        new GetRunbookRunLogsRequest { RunId = otherSpaceRun.Id, SpaceId = fixture.Project.SpaceId }));

                await Should.ThrowAsync<RunbookEntityNotFoundException>(() =>
                    mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                        new GetRunbookRunLogsRequest { RunId = int.MaxValue, SpaceId = fixture.Project.SpaceId }));
            },
            CurrentUser(ViewerUserId));

        await Run<IMediator>(
            async mediator =>
            {
                var crossSpaceDenied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                        new GetRunbookRunRequest { RunId = otherSpaceRun.Id, SpaceId = fixture.Project.SpaceId }));
                crossSpaceDenied.Permission.ShouldBe(Permission.RunbookView);

                var missingDenied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                        new GetRunbookRunRequest { RunId = int.MaxValue, SpaceId = fixture.Project.SpaceId }));
                missingDenied.Permission.ShouldBe(Permission.RunbookView);
            },
            CurrentUser(UnprivilegedUserId));

        otherSpaceId.ShouldBeGreaterThan(fixture.Project.SpaceId);
        otherSpaceRunbook.SpaceId.ShouldBe(otherSpaceId);
    }

    [Fact]
    public async Task RunbookProcessScoped_CrossSpaceRunbookId_IsRejectedAsNotFoundBeforeHandler()
    {
        var fixture = await SeedFixtureAsync();
        var (_, otherSpaceRunbook, _) = await SeedOtherSpaceRunAsync(fixture.Project.SpaceId + 2);

        await AssignPermissionsAsync(ViewerUserId, fixture.Project, Permission.RunbookView);

        await Run<IMediator>(
            async mediator =>
            {
                var processCrossSpace = await Should.ThrowAsync<ResourceNotFoundException>(() =>
                    mediator.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(
                        new GetDeploymentProcessRequest
                        {
                            Id = fixture.Project.DeploymentProcessId,
                            RunbookId = otherSpaceRunbook.Id,
                            SpaceId = fixture.Project.SpaceId
                        }));

                processCrossSpace.Message.ShouldBe(ResourceNotFoundException.PublicMessage);

                var stepCrossSpace = await Should.ThrowAsync<ResourceNotFoundException>(() =>
                    mediator.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(
                        new GetDeploymentStepRequest
                        {
                            Id = fixture.ProjectStep.Id,
                            RunbookId = otherSpaceRunbook.Id,
                            SpaceId = fixture.Project.SpaceId
                        }));

                stepCrossSpace.Message.ShouldBe(ResourceNotFoundException.PublicMessage);

                var stepMissingRunbook = await Should.ThrowAsync<ProcessContextMismatchException>(() =>
                    mediator.RequestAsync<GetDeploymentStepRequest, GetDeploymentStepResponse>(
                        new GetDeploymentStepRequest
                        {
                            Id = fixture.ProjectStep.Id,
                            RunbookId = int.MaxValue,
                            SpaceId = fixture.Project.SpaceId
                        }));

                stepMissingRunbook.Message.ShouldNotContain(fixture.Project.DeploymentProcessId.ToString());
            },
            CurrentUser(ViewerUserId));
    }

    private async Task<(int SpaceId, Runbook Runbook, RunbookRun Run)> SeedOtherSpaceRunAsync(int spaceId)
    {
        Runbook runbook = null;
        RunbookRun run = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            if (!await db.Set<Space>().AnyAsync(s => s.Id == spaceId))
            {
                db.Add(new Space { Id = spaceId, Name = $"Other Space {spaceId}", Slug = $"other-space-{spaceId}" });
                await db.SaveChangesAsync();
            }

            var builder = new TestDataBuilder(repository, unitOfWork);
            var process = await builder.CreateProjectDeploymentProcessAsync($"Other Space Project {spaceId}", spaceId);
            var project = await repository.GetByIdAsync<SquidProject>(process.ProjectId);
            runbook = await builder.CreateRunbookAsync(project.Id, spaceId, $"Other Space Runbook {spaceId}");
            var environment = new Squid.Core.Persistence.Entities.Deployments.Environment
            {
                Name = $"Other Space Env {spaceId}",
                Slug = $"other-space-env-{spaceId}",
                SpaceId = spaceId
            };
            db.Add(environment);
            await db.SaveChangesAsync();

            var snapshot = new RunbookSnapshot
            {
                RunbookId = runbook.Id,
                Version = 1,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = EditorUserId,
                SnapshotData = [0],
                ContentHash = "test"
            };
            db.Add(snapshot);
            await db.SaveChangesAsync();

            var task = await builder.CreateServerTaskAsync(TaskState.Success);
            task.ProjectId = project.Id;
            task.SpaceId = spaceId;
            task.EnvironmentId = environment.Id;
            task.ServerTaskType = RunbookTaskTypes.Runbook;

            run = new RunbookRun
            {
                RunbookId = runbook.Id,
                SnapshotId = snapshot.Id,
                Task = task,
                ProjectId = project.Id,
                SpaceId = spaceId,
                EnvironmentId = environment.Id,
                InitiatedBy = EditorUserId
            };
            db.Add(run);
            await db.SaveChangesAsync();
        });

        return (spaceId, runbook, run);
    }

    private async Task<Fixture> SeedFixtureAsync()
    {
        Fixture fixture = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var projectProcess = await builder.CreateProjectDeploymentProcessAsync("Runbook Auth Project");
            var project = await repository.GetByIdAsync<SquidProject>(projectProcess.ProjectId);

            var otherProcess = await builder.CreateProjectDeploymentProcessAsync("Other Runbook Auth Project");
            var otherProject = await repository.GetByIdAsync<SquidProject>(otherProcess.ProjectId);

            var runbook = await builder.CreateRunbookAsync(project.Id, project.SpaceId, "Persisted Runbook");
            var runbookStep = await builder.CreateDeploymentStepAsync(runbook.ProcessId, 1, "Runbook step");
            var projectStep = await builder.CreateDeploymentStepAsync(project.DeploymentProcessId, 1, "Project step");

            fixture = new Fixture
            {
                Project = project,
                OtherProject = otherProject,
                Runbook = runbook,
                RunbookStep = runbookStep,
                ProjectStep = projectStep
            };
        });

        return fixture;
    }

    private async Task AssignPermissionsAsync(
        int userId,
        SquidProject scopeProject,
        params Permission[] permissions)
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(
            async (teamProvider, roleProvider, scopedRoleProvider) =>
            {
                var team = new Team
                {
                    Name = $"Authorization Team {userId}",
                    Description = "Runbook authorization test team",
                    SpaceId = scopeProject.SpaceId
                };
                await teamProvider.AddAsync(team);
                await teamProvider.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

                var role = new UserRole
                {
                    Name = $"Authorization Role {userId}",
                    IsBuiltIn = false
                };
                await roleProvider.AddAsync(role);
                await roleProvider.SetPermissionsAsync(
                    role.Id,
                    permissions.Select(permission => permission.ToString()).ToList());

                var scopedRole = new ScopedUserRole
                {
                    TeamId = team.Id,
                    UserRoleId = role.Id,
                    SpaceId = scopeProject.SpaceId
                };
                await scopedRoleProvider.AddAsync(scopedRole);
                await scopedRoleProvider.SetProjectScopeAsync(scopedRole.Id, [scopeProject.Id]);
            });
    }

    private async Task AssertRunbookNameAsync(int runbookId, string expected)
    {
        await Run<SquidDbContext>(async db =>
        {
            db.ChangeTracker.Clear();
            (await db.Set<Runbook>().SingleAsync(runbook => runbook.Id == runbookId))
                .Name.ShouldBe(expected);
        });
    }

    private async Task AssertStepNameAsync(int stepId, string expected)
    {
        await Run<SquidDbContext>(async db =>
        {
            db.ChangeTracker.Clear();
            (await db.Set<DeploymentStep>().SingleAsync(step => step.Id == stepId))
                .Name.ShouldBe(expected);
        });
    }

    private static Action<ContainerBuilder> CurrentUser(int userId) =>
        builder => builder.RegisterInstance<ICurrentUser>(new FixedCurrentUser(userId)).SingleInstance();

    private static CreateOrUpdateDeploymentStepModel ReplacementStep(string name) => new()
    {
        Name = name,
        StepType = "Action",
        Condition = "Success",
        Properties = [],
        Actions = []
    };

    private sealed class Fixture
    {
        public SquidProject Project { get; init; }
        public SquidProject OtherProject { get; init; }
        public Runbook Runbook { get; init; }
        public DeploymentStep RunbookStep { get; init; }
        public DeploymentStep ProjectStep { get; init; }
    }

    private sealed class FixedCurrentUser(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"authorization-user-{id}";
        public bool IsInternal => false;
    }
}

[CollectionDefinition("RunbookAuthorization")]
public sealed class RunbookAuthorizationCollection
{
}
