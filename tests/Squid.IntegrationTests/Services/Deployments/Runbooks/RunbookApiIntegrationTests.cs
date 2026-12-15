using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Teams;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Requests.Deployments.Runbook;
using Squid.Message.Requests.Deployments.ServerTask;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.IntegrationTests.Services.Deployments.Runbooks;

[Collection("RunbookApi")]
public class RunbookApiIntegrationTests : IntegrationTestBase<RunbookApiIntegrationTests>
{
    private const int ViewerUserId = 5101;
    private const int EditorUserId = 5102;
    private const int OtherProjectViewerUserId = 5103;
    private const int RunnerUserId = 5104;
    private const int PublisherUserId = 5105;
    private const int EnvironmentRestrictedRunnerUserId = 5106;
    private static readonly Guid TestTopic = Guid.NewGuid();

    public RunbookApiIntegrationTests()
        : base(
            $"runbook_api_{TestTopic:N}",
            $"squid_it_runbook_api_{TestTopic:N}")
    {
    }

    [Fact]
    public async Task ApiMessages_CreateListDetailUpdateCopyDelete_WorkTogether()
    {
        var fixture = await SeedProjectAsync();
        await AssignPermissionsAsync(
            EditorUserId,
            fixture.Project,
            Permission.RunbookView,
            Permission.RunbookEdit);

        await Run<IMediator>(
            async mediator =>
            {
                var created = await mediator.SendAsync<CreateRunbookCommand, CreateRunbookResponse>(
                    new CreateRunbookCommand
                    {
                        Runbook = new CreateRunbookModel
                        {
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId,
                            Name = "  API Recovery  ",
                            Description = "  recovery process  ",
                            Tags = [" ops ", "OPS"]
                        }
                    });

                created.Data.Name.ShouldBe("API Recovery");
                created.Data.ProjectId.ShouldBe(fixture.Project.Id);
                created.Data.ProcessId.ShouldBeGreaterThan(0);

                var listed = await mediator.RequestAsync<GetRunbooksRequest, GetRunbooksResponse>(
                    new GetRunbooksRequest
                    {
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId,
                        PageIndex = 1,
                        PageSize = 1
                    });
                listed.Data.TotalCount.ShouldBe(1);
                listed.Data.Items.Single().Id.ShouldBe(created.Data.Id);

                var detail = await mediator.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                    new GetRunbookRequest
                    {
                        Id = created.Data.Id,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId
                    });
                detail.Data.ProcessId.ShouldBe(created.Data.ProcessId);

                var updated = await mediator.SendAsync<UpdateRunbookCommand, UpdateRunbookResponse>(
                    new UpdateRunbookCommand
                    {
                        Id = created.Data.Id,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId,
                        Runbook = new UpdateRunbookModel
                        {
                            Name = "API Recovery Updated",
                            Tags = ["updated"]
                        }
                    });
                updated.Data.ProcessId.ShouldBe(created.Data.ProcessId);

                var copied = await mediator.SendAsync<CopyRunbookCommand, CopyRunbookResponse>(
                    new CopyRunbookCommand
                    {
                        SourceRunbookId = created.Data.Id,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId
                    });
                copied.Data.Id.ShouldNotBe(created.Data.Id);
                copied.Data.ProcessId.ShouldNotBe(created.Data.ProcessId);

                var deleted = await mediator.SendAsync<DeleteRunbookCommand, DeleteRunbookResponse>(
                    new DeleteRunbookCommand
                    {
                        Id = copied.Data.Id,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId
                    });
                deleted.Data.Id.ShouldBe(copied.Data.Id);
            },
            CurrentUser(EditorUserId));

        await Run<SquidDbContext>(async db =>
        {
            db.ChangeTracker.Clear();
            var runbooks = await db.Set<Runbook>()
                .Where(runbook => runbook.ProjectId == fixture.Project.Id)
                .ToListAsync();
            runbooks.Count.ShouldBe(1);
            runbooks[0].Name.ShouldBe("API Recovery Updated");
            (await db.Set<DeploymentProcess>().AnyAsync(
                process => process.Id == fixture.Project.DeploymentProcessId)).ShouldBeTrue();
        });
    }

    [Fact]
    public async Task ApiMessages_DuplicateInvalidAndMissingInputs_AreRejectedWithoutMutation()
    {
        var fixture = await SeedProjectAsync();
        await AssignPermissionsAsync(
            EditorUserId,
            fixture.Project,
            Permission.RunbookView,
            Permission.RunbookEdit);

        await Run<IMediator>(
            async mediator =>
            {
                await mediator.SendAsync<CreateRunbookCommand, CreateRunbookResponse>(
                    new CreateRunbookCommand
                    {
                        Runbook = new CreateRunbookModel
                        {
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId,
                            Name = "Recovery"
                        }
                    });

                var conflict = await Should.ThrowAsync<InvalidOperationException>(() =>
                    mediator.SendAsync<CreateRunbookCommand, CreateRunbookResponse>(
                        new CreateRunbookCommand
                        {
                            Runbook = new CreateRunbookModel
                            {
                                ProjectId = fixture.Project.Id,
                                SpaceId = fixture.Project.SpaceId,
                                Name = " recovery "
                            }
                        }));
                conflict.Message.ShouldContain("already exists");

                var validation = await Should.ThrowAsync<FluentValidation.ValidationException>(() =>
                    mediator.SendAsync<CreateRunbookCommand, CreateRunbookResponse>(
                        new CreateRunbookCommand
                        {
                            Runbook = new CreateRunbookModel
                            {
                                ProjectId = fixture.Project.Id,
                                SpaceId = fixture.Project.SpaceId,
                                Name = " "
                            }
                        }));
                validation.Errors.ShouldContain(error => error.PropertyName == "Runbook.Name");

                await Should.ThrowAsync<InvalidOperationException>(() =>
                    mediator.RequestAsync<GetRunbookRequest, GetRunbookResponse>(
                        new GetRunbookRequest
                        {
                            Id = 999999,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId
                        }));
            },
            CurrentUser(EditorUserId));

        await Run<SquidDbContext>(async db =>
        {
            db.ChangeTracker.Clear();
            (await db.Set<Runbook>().CountAsync(
                runbook => runbook.ProjectId == fixture.Project.Id)).ShouldBe(1);
        });
    }

    [Fact]
    public async Task ApiMessages_ListIsProjectScopedAndUsesPersistedAuthorizationScope()
    {
        var fixture = await SeedProjectAsync();
        await AssignPermissionsAsync(
            OtherProjectViewerUserId,
            fixture.OtherProject,
            Permission.RunbookView);

        await Run<IRunbookService>(
            async service =>
            {
                await service.CreateRunbookAsync(new CreateRunbookCommand
                {
                    Runbook = new CreateRunbookModel
                    {
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId,
                        Name = "Project A Runbook"
                    }
                });
            });
        await Run<IRunbookService>(
            async service =>
            {
                await service.CreateRunbookAsync(new CreateRunbookCommand
                {
                    Runbook = new CreateRunbookModel
                    {
                        ProjectId = fixture.OtherProject.Id,
                        SpaceId = fixture.OtherProject.SpaceId,
                        Name = "Project B Runbook"
                    }
                });
            });

        await Run<IMediator>(
            async mediator =>
            {
                var denied = await Should.ThrowAsync<InvalidOperationException>(() =>
                    mediator.RequestAsync<GetRunbooksRequest, GetRunbooksResponse>(
                        new GetRunbooksRequest
                        {
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId,
                            PageIndex = 1,
                            PageSize = 20
                        }));
                denied.Message.ShouldContain(nameof(Permission.RunbookView));

                var allowed = await mediator.RequestAsync<GetRunbooksRequest, GetRunbooksResponse>(
                    new GetRunbooksRequest
                    {
                        ProjectId = fixture.OtherProject.Id,
                        SpaceId = fixture.OtherProject.SpaceId,
                        PageIndex = 1,
                        PageSize = 20
                    });
                allowed.Data.TotalCount.ShouldBe(1);
                allowed.Data.Items.Single().ProjectId.ShouldBe(fixture.OtherProject.Id);
            },
            CurrentUser(OtherProjectViewerUserId));
    }

    [Fact]
    public async Task ApiMessages_RunbookProcessDetail_RequiresRunbookReadAndRejectsMismatch()
    {
        var fixture = await SeedProjectAsync();
        int runbookId = 0;
        int processId = 0;
        await Run<IRunbookService>(
            async service =>
            {
                var created = await service.CreateRunbookAsync(new CreateRunbookCommand
                {
                    Runbook = new CreateRunbookModel
                    {
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId,
                        Name = "Process Context"
                    }
                });
                runbookId = created.Id;
                processId = created.ProcessId;
            });

        await AssignPermissionsAsync(
            ViewerUserId,
            fixture.Project,
            Permission.RunbookView);

        await Run<IMediator>(
            async mediator =>
            {
                var detail = await mediator.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(
                    new GetDeploymentProcessRequest
                    {
                        Id = processId,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId,
                        RunbookId = runbookId
                    });
                detail.Data.DeploymentProcess.Id.ShouldBe(processId);

                var denied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                    mediator.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(
                        new GetDeploymentProcessRequest
                        {
                            Id = processId,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId
                        }));
                denied.Permission.ShouldBe(Permission.ProcessView);
            },
            CurrentUser(ViewerUserId));

        await Run<IMediator>(
            async mediator =>
            {
                await Should.ThrowAsync<ProcessContextMismatchException>(() =>
                    mediator.RequestAsync<GetDeploymentProcessRequest, GetDeploymentProcessResponse>(
                        new GetDeploymentProcessRequest
                        {
                            Id = processId,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId
                        }));
            },
            InternalCurrentUser());

        await Run<IMediator>(
            async mediator =>
            {
                var denied = await Should.ThrowAsync<InvalidOperationException>(() =>
                    mediator.SendAsync<CreateDeploymentStepCommand, CreateDeploymentStepResponse>(
                        new CreateDeploymentStepCommand
                        {
                            ProcessId = processId,
                            ProjectId = fixture.Project.Id,
                            SpaceId = fixture.Project.SpaceId,
                            RunbookId = runbookId,
                            Step = new CreateOrUpdateDeploymentStepModel
                            {
                                Name = "Denied step",
                                StepType = "Action",
                                Condition = "Success",
                                Properties = [],
                                Actions = []
                            }
                        }));
                denied.Message.ShouldContain(nameof(Permission.RunbookEdit));
            },
            CurrentUser(ViewerUserId));
    }

    [Fact]
    public async Task EligibleEnvironments_UsesRunPermissionAndPersistedSnapshotAndTargetScope()
    {
        var fixture = await SeedProjectAsync();
        await AssignPermissionsAsync(RunnerUserId, fixture.Project, Permission.RunbookRun);
        await AssignPermissionsAsync(PublisherUserId, fixture.Project, Permission.RunbookPublish);

        var runbook = await Run<IRunbookService, RunbookDto>(service =>
            service.CreateRunbookAsync(new CreateRunbookCommand
            {
                Runbook = new CreateRunbookModel
                {
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId,
                    Name = "Eligible environments"
                }
            }));

        var unpublished = await Run<IMediator, GetRunbookEligibleEnvironmentsResponse>(
            mediator => mediator.RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                new GetRunbookEligibleEnvironmentsRequest
                {
                    Id = runbook.Id,
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId
                }),
            CurrentUser(RunnerUserId));
        unpublished.Data.Environments.ShouldBeEmpty();

        var eligibleEnvironmentId = 0;
        var scopedOutEnvironmentId = 0;
        var incompletePollingEnvironmentId = 0;
        await Run<SquidDbContext>(async db =>
        {
            var eligibleEnvironment = new Squid.Core.Persistence.Entities.Deployments.Environment
            {
                SpaceId = fixture.Project.SpaceId,
                Name = "Runbook eligible",
                Slug = "runbook-eligible",
                SortOrder = 1
            };
            var scopedOutEnvironment = new Squid.Core.Persistence.Entities.Deployments.Environment
            {
                SpaceId = fixture.Project.SpaceId,
                Name = "Runbook scoped out",
                Slug = "runbook-scoped-out",
                SortOrder = 2
            };
            var foreignEnvironment = new Squid.Core.Persistence.Entities.Deployments.Environment
            {
                SpaceId = fixture.Project.SpaceId + 1,
                Name = "Runbook foreign space",
                Slug = "runbook-foreign-space",
                SortOrder = 3
            };
            var incompletePollingEnvironment = new Squid.Core.Persistence.Entities.Deployments.Environment
            {
                SpaceId = fixture.Project.SpaceId,
                Name = "Runbook incomplete polling",
                Slug = "runbook-incomplete-polling",
                SortOrder = 4
            };
            db.Set<Squid.Core.Persistence.Entities.Deployments.Environment>().AddRange(
                eligibleEnvironment, scopedOutEnvironment, foreignEnvironment, incompletePollingEnvironment);
            await db.SaveChangesAsync();
            eligibleEnvironmentId = eligibleEnvironment.Id;
            scopedOutEnvironmentId = scopedOutEnvironment.Id;
            incompletePollingEnvironmentId = incompletePollingEnvironment.Id;

            db.Set<Machine>().AddRange(
                MachineForEnvironment("eligible", fixture.Project.SpaceId, eligibleEnvironment.Id,
                    "{\"CommunicationStyle\":\"TentacleListening\",\"Uri\":\"https://127.0.0.1:10933/\",\"Thumbprint\":\"AABB\"}"),
                MachineForEnvironment("wrong-environment", fixture.Project.SpaceId, scopedOutEnvironment.Id,
                    "{\"CommunicationStyle\":\"TentacleListening\",\"Uri\":\"https://127.0.0.1:10934/\",\"Thumbprint\":\"CCDD\"}"),
                MachineForEnvironment("disabled", fixture.Project.SpaceId, eligibleEnvironment.Id,
                    "{\"CommunicationStyle\":\"TentacleListening\",\"Uri\":\"https://127.0.0.1:10935/\",\"Thumbprint\":\"EEFF\"}", isDisabled: true),
                MachineForEnvironment("foreign-space", fixture.Project.SpaceId + 1, eligibleEnvironment.Id,
                    "{\"CommunicationStyle\":\"TentacleListening\",\"Uri\":\"https://127.0.0.1:10936/\",\"Thumbprint\":\"1122\"}"),
                MachineForEnvironment("unsupported-transport", fixture.Project.SpaceId, eligibleEnvironment.Id,
                    "{\"CommunicationStyle\":\"KubernetesApi\"}"),
                MachineForEnvironment("incomplete-polling", fixture.Project.SpaceId, incompletePollingEnvironment.Id,
                    "{\"CommunicationStyle\":\"TentaclePolling\",\"Thumbprint\":\"3344\"}"));

            var step = new DeploymentStep
            {
                ProcessId = runbook.ProcessId,
                StepOrder = 1,
                Name = "Run script",
                StepType = "Action",
                Condition = "Success",
                StartTrigger = string.Empty,
                PackageRequirement = string.Empty
            };
            db.Set<DeploymentStep>().Add(step);
            await db.SaveChangesAsync();

            var action = new DeploymentAction
            {
                StepId = step.Id,
                ActionOrder = 1,
                Name = "Inline Bash",
                ActionType = "Squid.Script",
                IsRequired = true
            };
            db.Set<DeploymentAction>().Add(action);
            await db.SaveChangesAsync();
            db.Set<ActionEnvironment>().AddRange(
                new ActionEnvironment { ActionId = action.Id, EnvironmentId = eligibleEnvironment.Id },
                new ActionEnvironment { ActionId = action.Id, EnvironmentId = incompletePollingEnvironment.Id });
            db.Set<DeploymentActionProperty>().AddRange(
                new DeploymentActionProperty
                {
                    ActionId = action.Id,
                    PropertyName = "Squid.Action.Script.ScriptSource",
                    PropertyValue = "Inline"
                },
                new DeploymentActionProperty
                {
                    ActionId = action.Id,
                    PropertyName = "Squid.Action.Script.Syntax",
                    PropertyValue = "Bash"
                },
                new DeploymentActionProperty
                {
                    ActionId = action.Id,
                    PropertyName = "Squid.Action.Script.ScriptBody",
                    PropertyValue = "echo eligible"
                });
            await db.SaveChangesAsync();
        });

        var published = await Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
            service.PublishRunbookAsync(new PublishRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = fixture.Project.Id,
                SpaceId = fixture.Project.SpaceId
            }));
        published.Version.ShouldBe(1);

        var eligible = await Run<IMediator, GetRunbookEligibleEnvironmentsResponse>(
            mediator => mediator.RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                new GetRunbookEligibleEnvironmentsRequest
                {
                    Id = runbook.Id,
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId
                }),
            CurrentUser(RunnerUserId));
        eligible.Data.Environments.Select(environment => environment.Id)
            .ShouldBe([eligibleEnvironmentId]);

        var ineligible = await Should.ThrowAsync<RunbookValidationException>(() =>
            Run<IRunbookService, RunbookRunDto>(service =>
                service.RunAsync(new RunRunbookCommand
                {
                    Id = runbook.Id,
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId,
                    EnvironmentId = incompletePollingEnvironmentId
                }), CurrentUser(RunnerUserId)));
        ineligible.Code.ShouldBe("runbook.environment_ineligible");

        await AssignPermissionsAsync(EnvironmentRestrictedRunnerUserId, fixture.Project, scopedOutEnvironmentId,
            Permission.RunbookRun);
        var restricted = await Run<IMediator, GetRunbookEligibleEnvironmentsResponse>(
            mediator => mediator.RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                new GetRunbookEligibleEnvironmentsRequest
                {
                    Id = runbook.Id,
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId
                }),
            CurrentUser(EnvironmentRestrictedRunnerUserId));
        restricted.Data.Environments.ShouldBeEmpty();

        await Run<IMediator>(async mediator =>
        {
            var denied = await Should.ThrowAsync<InvalidOperationException>(() =>
                mediator.SendAsync<PublishRunbookCommand, PublishRunbookResponse>(new PublishRunbookCommand
                {
                    Id = runbook.Id,
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId
                }));
            denied.Message.ShouldContain(nameof(Permission.RunbookPublish));
        }, CurrentUser(RunnerUserId));

        await Run<IMediator>(async mediator =>
        {
            var denied = await Should.ThrowAsync<InvalidOperationException>(() =>
                mediator.RequestAsync<GetRunbookEligibleEnvironmentsRequest, GetRunbookEligibleEnvironmentsResponse>(
                    new GetRunbookEligibleEnvironmentsRequest
                    {
                        Id = runbook.Id,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId
                    }));
            denied.Message.ShouldContain(nameof(Permission.RunbookRun));
        }, CurrentUser(PublisherUserId));

        var command = new RunRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = fixture.Project.Id,
            SpaceId = fixture.Project.SpaceId,
            EnvironmentId = eligibleEnvironmentId
        };

        await Run<IMediator, ISquidBackgroundJobClient, SquidDbContext>(async (mediator, jobs, db) =>
        {
            var rejected = await mediator.SendAsync<RunRunbookCommand, RunRunbookResponse>(command);

            rejected.Code.ShouldBe(HttpStatusCode.ServiceUnavailable);
            rejected.Data.State.ShouldBe(TaskState.Failed);
            jobs.ShouldBeOfType<MockSquidBackgroundJobClient>().EnqueuedJobs.ShouldHaveSingleItem();

            var failedTask = await db.Set<ServerTask>().AsNoTracking().SingleAsync(task => task.Id == rejected.Data.TaskId);
            failedTask.State.ShouldBe(TaskState.Failed);
            failedTask.CompletedTime.ShouldNotBeNull();
            failedTask.ErrorMessage.ShouldContain("Runbook execution could not be dispatched");
        }, CurrentUser(RunnerUserId));

        const string queuedJobId = "runbook-test-job";
        command.ExpectedSnapshotId = published.Id;
        command.IdempotencyKey = Guid.NewGuid();
        var sharedQueue = new MockSquidBackgroundJobClient { AsyncJobId = queuedJobId };
        Task<RunRunbookResponse> SubmitAsync() => Run<IMediator, RunRunbookResponse>(
            mediator => mediator.SendAsync<RunRunbookCommand, RunRunbookResponse>(command), builder =>
            {
                CurrentUser(RunnerUserId)(builder);
                builder.RegisterInstance(sharedQueue).As<ISquidBackgroundJobClient>();
            });
        var responses = await Task.WhenAll(SubmitAsync(), SubmitAsync());
        var accepted = responses[0].Data;
        responses.Select(response => response.Data.Id).ShouldBe([accepted.Id, accepted.Id]);
        responses[1].Data.TaskId.ShouldBe(accepted.TaskId);
        responses[0].Code.ShouldBe(HttpStatusCode.Accepted);
        accepted.SnapshotId.ShouldBe(published.Id);
        accepted.SnapshotVersion.ShouldBe(1);
        accepted.InitiatedBy.ShouldBe(RunnerUserId);
        accepted.State.ShouldBe(TaskState.Pending);
        sharedQueue.EnqueuedJobs.Single().Parameters.Single().Type.ShouldBe(typeof(IRunbookTaskExecutor));

        var republished = await Run<IRunbookService, RunbookPublishedSnapshotDto>(service =>
            service.PublishRunbookAsync(new PublishRunbookCommand
            {
                Id = runbook.Id,
                ProjectId = fixture.Project.Id,
                SpaceId = fixture.Project.SpaceId
            }));
        republished.Id.ShouldNotBe(published.Id);
        (await SubmitAsync()).Data.Id.ShouldBe(accepted.Id);
        sharedQueue.EnqueuedJobs.ShouldHaveSingleItem();

        command.ExpectedSnapshotId = republished.Id;
        (await Should.ThrowAsync<RunbookConflictException>(SubmitAsync)).Code.ShouldBe("runbook.idempotency_conflict");
        command.ExpectedSnapshotId = published.Id;
        command.IdempotencyKey = Guid.NewGuid();
        (await Should.ThrowAsync<RunbookConflictException>(SubmitAsync)).Code.ShouldBe("runbook.snapshot_changed");

        var settings = new UpdateRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = runbook.ProjectId,
            SpaceId = runbook.SpaceId,
            Runbook = new UpdateRunbookModel { Name = runbook.Name, AllowedEnvironmentIds = [scopedOutEnvironmentId] }
        };
        var updated = await Run<IRunbookService, RunbookDto>(service => service.UpdateRunbookAsync(settings));
        updated.AllowedEnvironmentIds.ShouldBe([scopedOutEnvironmentId]);
        var restrictedSettings = await Run<IRunbookService, GetRunbookEligibleEnvironmentsResponseData>(service =>
            service.GetEligibleEnvironmentsAsync(new GetRunbookEligibleEnvironmentsRequest
            {
                Id = runbook.Id, ProjectId = runbook.ProjectId, SpaceId = runbook.SpaceId
            }));
        restrictedSettings.Environments.ShouldBeEmpty();
        command.ExpectedSnapshotId = republished.Id;
        (await Should.ThrowAsync<RunbookValidationException>(SubmitAsync)).Code.ShouldBe("runbook.environment_not_allowed");
        settings.Runbook.AllowedEnvironmentIds = null;
        (await Run<IRunbookService, RunbookDto>(service => service.UpdateRunbookAsync(settings)))
            .AllowedEnvironmentIds.ShouldBe([scopedOutEnvironmentId]);
        settings.Runbook.AllowedEnvironmentIds = [];
        (await Run<IRunbookService, RunbookDto>(service => service.UpdateRunbookAsync(settings)))
            .AllowedEnvironmentIds.ShouldBeEmpty();

        await Run<SquidDbContext>(async db =>
        {
            var saved = await db.Set<RunbookRun>().Include(run => run.Task).SingleAsync(run => run.Id == accepted.Id);
            saved.SnapshotId.ShouldBe(published.Id);
            saved.RunbookId.ShouldBe(runbook.Id);
            saved.EnvironmentId.ShouldBe(eligibleEnvironmentId);
            saved.Task.Id.ShouldBe(accepted.TaskId);
            saved.Task.ServerTaskType.ShouldBe(RunbookTaskTypes.Runbook);
            saved.Task.State.ShouldBe(TaskState.Pending);
            saved.Task.JobId.ShouldBe(queuedJobId);
            (await db.Set<RunbookRun>().CountAsync(r => r.RunbookId == runbook.Id)).ShouldBe(2);
            (await db.Set<ServerTask>().CountAsync(t => t.ProjectId == runbook.ProjectId)).ShouldBe(2);
            (await db.Set<Deployment>().AnyAsync(d => d.ProjectId == fixture.Project.Id)).ShouldBeFalse();
            (await db.Set<Release>().AnyAsync(r => r.ProjectId == fixture.Project.Id)).ShouldBeFalse();
        });

        await Run<IServerTaskDataProvider, SquidDbContext>(async (tasks, db) =>
        {
            await tasks.TransitionStateAsync(accepted.TaskId, TaskState.Pending, TaskState.Executing);
            await Should.ThrowAsync<ServerTaskStateTransitionException>(() =>
                tasks.TransitionStateAsync(accepted.TaskId, TaskState.Pending, TaskState.Executing));

            var claimed = await db.Set<ServerTask>().SingleAsync(task => task.Id == accepted.TaskId);
            claimed.State.ShouldBe(TaskState.Executing);
            claimed.StartTime.ShouldNotBeNull();
        });
    }

    [Fact]
    public async Task CancelRun_RequiresRunPermissionInPersistedEnvironmentAndIsIdempotent()
    {
        var fixture = await SeedProjectAsync();
        var run = await SeedRunAsync(fixture.Project, TaskState.Pending);
        await AssignPermissionsAsync(RunnerUserId, fixture.Project, run.EnvironmentId, Permission.RunbookRun);
        await AssignPermissionsAsync(EnvironmentRestrictedRunnerUserId, fixture.Project, run.EnvironmentId + 1000, Permission.RunbookRun);
        await AssignPermissionsAsync(ViewerUserId, fixture.Project, Permission.RunbookView, Permission.TaskCancel);

        Task CancelAsync(int userId) => Run<IMediator>(mediator =>
            mediator.SendAsync<CancelRunbookRunCommand, CancelRunbookRunResponse>(
                new CancelRunbookRunCommand { RunId = run.Id, SpaceId = run.SpaceId }), CurrentUser(userId));

        await Should.ThrowAsync<InvalidOperationException>(() => CancelAsync(ViewerUserId));
        await Should.ThrowAsync<InvalidOperationException>(() => CancelAsync(EnvironmentRestrictedRunnerUserId));
        await CancelAsync(RunnerUserId);
        await CancelAsync(RunnerUserId);
        await Run<IServerTaskDataProvider>(async tasks =>
            (await tasks.GetServerTaskByIdNoTrackingAsync(run.ServerTaskId)).State.ShouldBe(TaskState.Cancelled));
    }

    [Fact]
    public async Task RunbookRun_UnpublishedRunbook_RollsBackTaskAndRun()
    {
        var fixture = await SeedProjectAsync();
        await AssignPermissionsAsync(RunnerUserId, fixture.Project, Permission.RunbookRun);
        var runbook = await Run<IRunbookService, RunbookDto>(service =>
            service.CreateRunbookAsync(new CreateRunbookCommand
            {
                Runbook = new CreateRunbookModel
                {
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId,
                    Name = "Invalid snapshot run"
                }
            }));

        var error = await Should.ThrowAsync<RunbookValidationException>(() =>
            Run<IRunbookService, RunbookRunDto>(service =>
                service.RunAsync(new RunRunbookCommand
                {
                    Id = runbook.Id,
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId,
                    EnvironmentId = 999999
                }),
                CurrentUser(RunnerUserId)));
        error.Code.ShouldBe("runbook.not_published");

        // Also verify transactional rollback inside CreateAsync when snapshot mismatch fails mid-transaction.
        await Should.ThrowAsync<RunbookConflictException>(() =>
            Run<IRunbookRunDataProvider, RunbookRun>(provider =>
                provider.CreateAsync(new RunbookRun
                {
                    RunbookId = runbook.Id,
                    SnapshotId = 999999,
                    ProjectId = fixture.Project.Id,
                    SpaceId = fixture.Project.SpaceId,
                    EnvironmentId = 999999,
                    InitiatedBy = RunnerUserId,
                    Task = new ServerTask
                    {
                        Name = "Should roll back",
                        ServerTaskType = RunbookTaskTypes.Runbook,
                        State = TaskState.Pending,
                        ProjectId = fixture.Project.Id,
                        SpaceId = fixture.Project.SpaceId,
                        EnvironmentId = 999999
                    }
                })));

        await Run<SquidDbContext>(async db =>
        {
            (await db.Set<RunbookRun>().AnyAsync(run => run.RunbookId == runbook.Id)).ShouldBeFalse();
            (await db.Set<ServerTask>().AnyAsync(task => task.ProjectId == fixture.Project.Id)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task RunReads_ReturnPinnedVersionCurrentStatusAndPagedLogs_WithRunbookViewOnly()
    {
        var fixture = await SeedProjectAsync();
        var run = await SeedRunAsync(fixture.Project, TaskState.Failed);
        await AssignPermissionsAsync(ViewerUserId, fixture.Project, run.EnvironmentId, Permission.RunbookView);
        await Run<IServerTaskService>(async tasks =>
        {
            await tasks.AddLogAsync(run.ServerTaskId, 1, ServerTaskLogCategory.Info, "First log", "Runbook test");
            await tasks.AddLogAsync(run.ServerTaskId, 2, ServerTaskLogCategory.Error, "Last log", "Runbook test");
        });

        await Run<IMediator>(async mediator =>
        {
            var status = await mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                new GetRunbookRunRequest { RunId = run.Id, SpaceId = run.SpaceId });
            status.Data.Id.ShouldBe(run.Id);
            status.Data.TaskId.ShouldBe(run.ServerTaskId);
            status.Data.SnapshotId.ShouldBe(run.SnapshotId);
            status.Data.SnapshotVersion.ShouldBe(1);
            status.Data.EnvironmentId.ShouldBe(run.EnvironmentId);
            status.Data.State.ShouldBe(TaskState.Failed);
            status.Data.CompletedTime.ShouldNotBeNull();
            status.Data.ErrorMessage.ShouldBe("Script failed");

            var page = await mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                new GetRunbookRunLogsRequest { RunId = run.Id, SpaceId = run.SpaceId, Take = 1 });
            page.Data.Items.Single().MessageText.ShouldBe("First log");
            page.Data.HasMore.ShouldBeTrue();
            page.Data.NextAfterSequenceNumber.ShouldBe(1L);

            var next = await mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                new GetRunbookRunLogsRequest { RunId = run.Id, SpaceId = run.SpaceId, AfterSequenceNumber = page.Data.NextAfterSequenceNumber });
            next.Data.Items.Single().MessageText.ShouldBe("Last log");
            next.Data.HasMore.ShouldBeFalse();

            await Should.ThrowAsync<RunbookEntityNotFoundException>(() =>
                mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                    new GetRunbookRunRequest { RunId = int.MaxValue, SpaceId = run.SpaceId }));
            await Should.ThrowAsync<RunbookEntityNotFoundException>(() =>
                mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                    new GetRunbookRunLogsRequest { RunId = int.MaxValue, SpaceId = run.SpaceId }));
        }, CurrentUser(ViewerUserId));
    }

    [Theory]
    [InlineData("task-view-only")]
    [InlineData("wrong-project")]
    [InlineData("wrong-project-group")]
    [InlineData("wrong-space")]
    [InlineData("wrong-environment")]
    public async Task RunReads_EnforceScopeOnDedicatedAndSharedTaskRoutes(string scope)
    {
        var fixture = await SeedProjectAsync();
        var run = await SeedRunAsync(fixture.Project, TaskState.Pending);
        await AssignPermissionsInScopeAsync(ViewerUserId, null, null, null, [Permission.TaskView]);

        switch (scope)
        {
            case "wrong-project":
                await AssignPermissionsAsync(ViewerUserId, fixture.OtherProject, Permission.RunbookView);
                break;
            case "wrong-project-group":
                await AssignPermissionsInScopeAsync(ViewerUserId, fixture.Project.SpaceId, null, null,
                    [Permission.RunbookView], fixture.OtherProject.ProjectGroupId);
                break;
            case "wrong-space":
                var otherSpaceId = await Run<SquidDbContext, int>(async db =>
                {
                    var space = new Space { Id = fixture.Project.SpaceId + 1, Name = "Another space", Slug = "another-space" };
                    db.Add(space);
                    await db.SaveChangesAsync();
                    return space.Id;
                });
                await AssignPermissionsInScopeAsync(ViewerUserId, otherSpaceId, null, null, [Permission.RunbookView]);
                break;
            case "wrong-environment":
                var otherEnvironmentId = await Run<SquidDbContext, int>(async db =>
                {
                    var environment = new Squid.Core.Persistence.Entities.Deployments.Environment
                    {
                        Name = "Other environment", Slug = "other-environment", SpaceId = fixture.Project.SpaceId
                    };
                    db.Add(environment);
                    await db.SaveChangesAsync();
                    return environment.Id;
                });
                await AssignPermissionsAsync(ViewerUserId, fixture.Project, otherEnvironmentId, Permission.RunbookView);
                break;
        }

        await Run<IMediator>(async mediator =>
        {
            await Denied(() => mediator.RequestAsync<GetRunbookRunRequest, GetRunbookRunResponse>(
                new GetRunbookRunRequest { RunId = run.Id, SpaceId = run.SpaceId }));
            await Denied(() => mediator.RequestAsync<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>(
                new GetRunbookRunLogsRequest { RunId = run.Id, SpaceId = run.SpaceId }));
            await Denied(() => mediator.RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(
                new GetServerTaskRequest { TaskId = run.ServerTaskId }));
            await Denied(() => mediator.RequestAsync<GetServerTaskDetailsRequest, GetServerTaskDetailsResponse>(
                new GetServerTaskDetailsRequest { TaskId = run.ServerTaskId }));
            await Denied(() => mediator.RequestAsync<GetServerTaskLogsRequest, GetServerTaskLogsResponse>(
                new GetServerTaskLogsRequest { TaskId = run.ServerTaskId }));
            await Denied(() => mediator.RequestAsync<WaitServerTaskProgressRequest, WaitServerTaskProgressResponse>(
                new WaitServerTaskProgressRequest { TaskId = run.ServerTaskId }));
            await Denied(() => mediator.RequestAsync<GetServerTaskNodeLogsRequest, GetServerTaskNodeLogsResponse>(
                new GetServerTaskNodeLogsRequest { TaskId = run.ServerTaskId, NodeId = 1 }));

            var list = await mediator.RequestAsync<GetServerTaskListRequest, GetServerTaskListResponse>(
                new GetServerTaskListRequest { ProjectId = fixture.Project.Id });
            list.Data.TotalCount.ShouldBe(0);
            list.Data.Items.ShouldBeEmpty();
        }, CurrentUser(ViewerUserId));

        static async Task Denied(Func<Task> request)
        {
            var denied = await Should.ThrowAsync<PermissionDeniedException>(request);
            denied.Permission.ShouldBe(Permission.RunbookView);
        }
    }

    [Theory]
    [InlineData(TaskState.Pending)]
    [InlineData(TaskState.Executing)]
    [InlineData(TaskState.Cancelling)]
    [InlineData(TaskState.Paused)]
    public async Task RunHistory_IncludesActiveRunsAndFiltersByOwnershipBeforePaging(string state)
    {
        var fixture = await SeedProjectAsync();
        var original = await SeedRunAsync(fixture.Project, TaskState.Success);
        var otherRunbook = await Run<IRunbookService, RunbookDto>(service => service.CreateRunbookAsync(new CreateRunbookCommand
        {
            Runbook = new CreateRunbookModel
            {
                ProjectId = fixture.Project.Id, SpaceId = fixture.Project.SpaceId, Name = "Other runbook"
            }
        }));
        RunbookRun newer = null;
        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var environment = await builder.CreateEnvironmentAsync("Restricted history environment");
            var task = await builder.CreateServerTaskAsync(state);
            task.ServerTaskType = RunbookTaskTypes.Runbook;
            task.ProjectId = original.ProjectId;
            task.SpaceId = original.SpaceId;
            task.EnvironmentId = environment.Id;
            newer = new RunbookRun
            {
                RunbookId = original.RunbookId,
                SnapshotId = original.SnapshotId,
                ProjectId = original.ProjectId,
                SpaceId = original.SpaceId,
                EnvironmentId = environment.Id,
                InitiatedBy = RunnerUserId,
                CreatedDate = original.CreatedDate.AddMinutes(1),
                Task = task
            };
            db.Add(newer);
            await db.SaveChangesAsync();
        });

        await AssignPermissionsAsync(ViewerUserId, fixture.Project, original.EnvironmentId, Permission.RunbookView);
        await AssignPermissionsAsync(RunnerUserId, fixture.Project, Permission.RunbookView);

        GetRunbookRunsRequest Page(int runbookId, int pageIndex) => new()
        {
            Id = runbookId, ProjectId = original.ProjectId, SpaceId = original.SpaceId, PageIndex = pageIndex, PageSize = 1
        };
        Task<GetRunbookRunsResponse> Read(int userId, GetRunbookRunsRequest request) =>
            Run<IMediator, GetRunbookRunsResponse>(mediator =>
                mediator.RequestAsync<GetRunbookRunsRequest, GetRunbookRunsResponse>(request), CurrentUser(userId));

        var restricted = (await Read(ViewerUserId, Page(original.RunbookId, 1))).Data;
        restricted.TotalCount.ShouldBe(1);
        restricted.Items.Single().Id.ShouldBe(original.Id);
        restricted.Items.Single().EnvironmentName.ShouldBe("Execution environment");
        restricted.Items.Single().SnapshotVersion.ShouldBe(1);

        var first = (await Read(RunnerUserId, Page(original.RunbookId, 1))).Data;
        first.TotalCount.ShouldBe(2);
        first.Items.Single().Id.ShouldBe(newer.Id);
        first.Items.Single().State.ShouldBe(state);
        (await Read(RunnerUserId, Page(original.RunbookId, 2))).Data.Items.Single().Id.ShouldBe(original.Id);
        (await Read(RunnerUserId, Page(otherRunbook.Id, 1))).Data.TotalCount.ShouldBe(0);
    }

    [Fact]
    public async Task GenericTaskActions_DoNotMutateOrResumeRunbookAsDeployment()
    {
        var fixture = await SeedProjectAsync();
        var run = await SeedRunAsync(fixture.Project, TaskState.Paused);
        await AssignPermissionsInScopeAsync(ViewerUserId, null, null, null, [Permission.TaskCreate, Permission.TaskCancel]);

        await Run<IMediator, IServerTaskControlService, ISquidBackgroundJobClient>(async (mediator, control, jobs) =>
        {
            await Should.ThrowAsync<RunbookTaskOperationNotSupportedException>(() =>
                mediator.SendAsync<ResumeServerTaskCommand, ResumeServerTaskResponse>(
                    new ResumeServerTaskCommand { TaskId = run.ServerTaskId }));
            await Should.ThrowAsync<RunbookTaskOperationNotSupportedException>(() =>
                mediator.SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(
                    new CancelServerTaskCommand { TaskId = run.ServerTaskId }));
            var forceCancelDenied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                mediator.SendAsync<ForceCancelServerTaskCommand, ForceCancelServerTaskResponse>(
                    new ForceCancelServerTaskCommand { TaskId = run.ServerTaskId }));
            forceCancelDenied.Permission.ShouldBe(Permission.AdministerSystem);
            await control.TryAutoResumeAsync(run.ServerTaskId);
            jobs.ShouldBeOfType<MockSquidBackgroundJobClient>().EnqueuedJobs.ShouldBeEmpty();
        }, CurrentUser(ViewerUserId));

        await Run<IMediator>(async mediator =>
        {
            await Should.ThrowAsync<RunbookTaskOperationNotSupportedException>(() =>
                mediator.SendAsync<ForceCancelServerTaskCommand, ForceCancelServerTaskResponse>(
                    new ForceCancelServerTaskCommand { TaskId = run.ServerTaskId }));
        });
    }

    [Fact]
    public async Task ForceCancel_RequiresSystemAdministratorForRunbook()
    {
        var fixture = await SeedProjectAsync();
        var run = await SeedRunAsync(fixture.Project, TaskState.Cancelling);
        var old = DateTimeOffset.UtcNow.AddMinutes(-5);
        await Run<SquidDbContext>(db => db.Set<ServerTask>().Where(task => task.Id == run.ServerTaskId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(task => task.LastModifiedDate, old)));
        await Run<IDeploymentLogWriter, IDeploymentCheckpointService, IInFlightScriptStore>(async (logs, checkpoints, scripts) =>
        {
            await logs.AddActivityNodeAsync(run.ServerTaskId, null, "Runbook", DeploymentActivityLogNodeType.Task,
                DeploymentActivityLogNodeStatus.Running, 0);
            await checkpoints.EnsureExistsAsync(run.ServerTaskId, deploymentId: null);
            await scripts.RecordDispatchedAsync(run.ServerTaskId, new DispatchSlot(1, 2, 3), "force-cancel-ticket");
        });

        await AssignPermissionsInScopeAsync(ViewerUserId, null, null, null, [Permission.TaskCancel]);
        await AssignPermissionsInScopeAsync(EditorUserId, null, null, null, [Permission.AdministerSystem]);
        var command = new ForceCancelServerTaskCommand { TaskId = run.ServerTaskId };

        await Run<IMediator>(async mediator =>
        {
            var denied = await Should.ThrowAsync<PermissionDeniedException>(() =>
                mediator.SendAsync<ForceCancelServerTaskCommand, ForceCancelServerTaskResponse>(command));
            denied.Permission.ShouldBe(Permission.AdministerSystem);
        }, CurrentUser(ViewerUserId));

        await Run<IMediator>(async mediator =>
        {
            await mediator.SendAsync<ForceCancelServerTaskCommand, ForceCancelServerTaskResponse>(command);
        }, CurrentUser(EditorUserId));
        await Run<SquidDbContext>(async db =>
        {
            var task = await db.Set<ServerTask>().SingleAsync(task => task.Id == run.ServerTaskId);
            task.State.ShouldBe(TaskState.Cancelled);
            task.ErrorMessage.ShouldContain("remote script outcome is unknown");
        });
        await Run<IDeploymentLogWriter, IInFlightScriptStore>(async (logs, scripts) =>
        {
            var root = (await logs.GetTreeByTaskIdAsync(run.ServerTaskId)).ShouldHaveSingleItem();
            root.Status.ShouldBe(DeploymentActivityLogNodeStatus.Failed);
            root.EndedAt.ShouldNotBeNull();
            (await scripts.ListAsync(run.ServerTaskId)).ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task Migration_BackfillsQueuedRunbookAndCanBeRepeated()
    {
        var fixture = await SeedProjectAsync();
        var run = await SeedRunAsync(fixture.Project, TaskState.Pending);
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, "20261202_harden_runbook_run.sql"));

        await Run<SquidDbContext>(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER tr_record_runbook_run_request ON runbook_run;
                ALTER TABLE runbook DROP COLUMN allowed_environment_ids;
                ALTER TABLE runbook_run DROP COLUMN idempotency_key;
                ALTER TABLE deployment_execution_checkpoint ALTER COLUMN deployment_id SET NOT NULL;
                """);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE server_task SET concurrency_tag = NULL WHERE id = {run.ServerTaskId}");
            await using var migration = db.Database.GetDbConnection().CreateCommand();
            migration.Transaction = transaction.GetDbTransaction();
            migration.CommandText = sql;
            await migration.ExecuteNonQueryAsync();
            await migration.ExecuteNonQueryAsync();

            var task = await db.Set<ServerTask>().AsNoTracking().SingleAsync(t => t.Id == run.ServerTaskId);
            task.ConcurrencyTag.ShouldBe($"runbook:{run.RunbookId}:env-{run.EnvironmentId}");
            (await db.Set<Runbook>().AsNoTracking().SingleAsync(r => r.Id == run.RunbookId)).AllowedEnvironmentIds.ShouldBeEmpty();
            (await db.Set<RunbookRun>().AsNoTracking().SingleAsync(r => r.Id == run.Id)).IdempotencyKey.ShouldBeNull();
            var nullable = await db.Database.SqlQueryRaw<string>("""
                SELECT is_nullable::text AS "Value"
                FROM information_schema.columns
                WHERE table_schema = current_schema() AND table_name = 'deployment_execution_checkpoint' AND column_name = 'deployment_id'
                """).SingleAsync();
            nullable.ShouldBe("YES");
            await transaction.RollbackAsync();
        });
    }

    private async Task<RunbookRun> SeedRunAsync(SquidProject project, string state)
    {
        RunbookRun run = null;
        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var runbook = await builder.CreateRunbookAsync(project.Id, project.SpaceId);
            var environment = await builder.CreateEnvironmentAsync("Execution environment");
            var task = await builder.CreateServerTaskAsync(state);
            task.ProjectId = project.Id;
            task.SpaceId = project.SpaceId;
            task.EnvironmentId = environment.Id;
            task.ServerTaskType = RunbookTaskTypes.Runbook;
            task.ErrorMessage = state == TaskState.Failed ? "Script failed" : null;

            var pinned = Snapshot(1);
            var newer = Snapshot(2);
            db.AddRange(pinned, newer);
            await db.SaveChangesAsync();
            runbook.PublishedSnapshotId = newer.Id;

            run = new RunbookRun
            {
                RunbookId = runbook.Id,
                SnapshotId = pinned.Id,
                Task = task,
                ProjectId = project.Id,
                SpaceId = project.SpaceId,
                EnvironmentId = environment.Id,
                InitiatedBy = RunnerUserId
            };
            db.Add(run);
            await db.SaveChangesAsync();

            RunbookSnapshot Snapshot(int version) => new()
            {
                RunbookId = runbook.Id,
                Version = version,
                PublishedAt = DateTimeOffset.UtcNow,
                PublishedBy = PublisherUserId,
                SnapshotData = [0],
                ContentHash = "test"
            };
        });
        return run;
    }

    private async Task<Fixture> SeedProjectAsync()
    {
        Fixture fixture = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var projectProcess = await builder.CreateProjectDeploymentProcessAsync("Runbook API Project");
            var project = await repository.GetByIdAsync<SquidProject>(projectProcess.ProjectId);

            var otherProcess = await builder.CreateProjectDeploymentProcessAsync("Other Runbook API Project");
            var otherProject = await repository.GetByIdAsync<SquidProject>(otherProcess.ProjectId);

            fixture = new Fixture
            {
                Project = project,
                OtherProject = otherProject
            };
        });

        return fixture;
    }

    private async Task AssignPermissionsAsync(
        int userId,
        SquidProject scopeProject,
        params Permission[] permissions) =>
        await AssignPermissionsAsync(userId, scopeProject, null, permissions);

    private Task AssignPermissionsAsync(
        int userId,
        SquidProject scopeProject,
        int? scopedEnvironmentId,
        params Permission[] permissions) =>
        AssignPermissionsInScopeAsync(userId, scopeProject.SpaceId, scopeProject.Id, scopedEnvironmentId, permissions);

    private async Task AssignPermissionsInScopeAsync(int userId, int? spaceId, int? projectId, int? environmentId,
        Permission[] permissions, int? projectGroupId = null)
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(
            async (teamProvider, roleProvider, scopedRoleProvider) =>
            {
                var team = new Team
                {
                    Name = $"Runbook API Team {userId} ({spaceId?.ToString() ?? "system"})",
                    Description = "Runbook API integration test team",
                    SpaceId = spaceId ?? 0
                };
                await teamProvider.AddAsync(team);
                await teamProvider.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

                var role = new UserRole
                {
                    Name = $"Runbook API Role {userId} ({spaceId?.ToString() ?? "system"})",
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
                    SpaceId = spaceId
                };
                await scopedRoleProvider.AddAsync(scopedRole);
                if (projectId.HasValue)
                    await scopedRoleProvider.SetProjectScopeAsync(scopedRole.Id, [projectId.Value]);
                if (environmentId.HasValue)
                    await scopedRoleProvider.SetEnvironmentScopeAsync(scopedRole.Id, [environmentId.Value]);
                if (projectGroupId.HasValue)
                    await scopedRoleProvider.SetProjectGroupScopeAsync(scopedRole.Id, [projectGroupId.Value]);
            });
    }

    private static Action<ContainerBuilder> CurrentUser(int userId) =>
        builder => builder.RegisterInstance<ICurrentUser>(new FixedCurrentUser(userId)).SingleInstance();

    private static Action<ContainerBuilder> InternalCurrentUser() =>
        builder => builder.RegisterInstance<ICurrentUser>(new FixedInternalUser()).SingleInstance();

    private static Machine MachineForEnvironment(
        string name,
        int spaceId,
        int environmentId,
        string endpoint,
        bool isDisabled = false) =>
        new()
        {
            Name = $"runbook-{name}",
            SpaceId = spaceId,
            Roles = "[]",
            EnvironmentIds = $"[{environmentId}]",
            Endpoint = endpoint,
            Slug = $"runbook-{name}",
            IsDisabled = isDisabled,
            HealthStatus = MachineHealthStatus.Healthy
        };

    private sealed class Fixture
    {
        public SquidProject Project { get; init; }
        public SquidProject OtherProject { get; init; }
    }

    private sealed class FixedCurrentUser(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"runbook-api-user-{id}";
        public bool IsInternal => false;
    }

    private sealed class FixedInternalUser : ICurrentUser
    {
        public int? Id => 8888;
        public string Name => "System";
        public bool IsInternal => true;
    }
}

[CollectionDefinition("RunbookApi")]
public sealed class RunbookApiCollection
{
}
