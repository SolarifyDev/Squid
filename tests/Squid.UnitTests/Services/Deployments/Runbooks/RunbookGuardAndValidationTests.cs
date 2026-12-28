using System.Linq;
using System.Linq.Expressions;
using System.Net;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.ProcessContext;
using Squid.Core.Middlewares.UnifyResponse;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Plans;
using Squid.Core.Validators.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Runbook;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;
using SquidRunbook = Squid.Core.Persistence.Entities.Deployments.Runbook;
using SquidServerTask = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookGuardAndValidationTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task ProcessContextSpecification_RejectsNonPositiveProcessId_OnCreateReorderAndOrderUpdate(int processId)
    {
        var guard = new Mock<IProcessContextGuard>();
        var repo = new Mock<IRepository>();
        var spec = new ProcessContextSpecification<IContext<IMessage>>(guard.Object, repo.Object);

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            spec.BeforeExecute(ContextOf(new CreateDeploymentStepCommand { ProcessId = processId }), CancellationToken.None));

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            spec.BeforeExecute(ContextOf(new ReorderDeploymentStepsCommand { ProcessId = processId }), CancellationToken.None));

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            spec.BeforeExecute(ContextOf(new UpdateDeploymentStepOrderCommand { ProcessId = processId }), CancellationToken.None));

        guard.Verify(g => g.ResolveForWriteAsync(It.IsAny<ProcessContextRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task ProcessContextSpecification_RejectsNonPositiveProcessId_OnUpdateAndDeleteStep(int processId)
    {
        var guard = new Mock<IProcessContextGuard>();
        var repo = new Mock<IRepository>();
        var spec = new ProcessContextSpecification<IContext<IMessage>>(guard.Object, repo.Object);

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            spec.BeforeExecute(ContextOf(new UpdateDeploymentStepCommand { Id = 10, ProcessId = processId }), CancellationToken.None));

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            spec.BeforeExecute(ContextOf(new DeleteDeploymentStepCommand { Ids = [10], ProcessId = processId }), CancellationToken.None));

        guard.Verify(g => g.ResolveForWriteAsync(It.IsAny<ProcessContextRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessContextSpecification_DeleteStep_WithMismatchedCanonicalProcessIdAndNoRunbookId_ThrowsNotFound()
    {
        var guard = new Mock<IProcessContextGuard>();
        var repo = new Mock<IRepository>();
        SetupSteps(repo, new DeploymentStep { Id = 77, ProcessId = 200 });

        var spec = new ProcessContextSpecification<IContext<IMessage>>(guard.Object, repo.Object);
        var command = new DeleteDeploymentStepCommand { ProcessId = 100, Ids = [77], SpaceId = 1 };

        var ex = await Should.ThrowAsync<DeploymentEntityNotFoundException>(() =>
            spec.BeforeExecute(ContextOf(command), CancellationToken.None));

        ex.Message.ShouldContain("77");
        guard.Verify(g => g.ResolveForWriteAsync(
            It.Is<ProcessContextRequest>(r => r.ProcessId == 100 && r.RunbookId == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessContextSpecification_DeleteStep_WithMismatchedCanonicalProcessIdAndRunbookId_ThrowsMismatch()
    {
        var guard = new Mock<IProcessContextGuard>();
        var repo = new Mock<IRepository>();
        SetupSteps(repo, new DeploymentStep { Id = 77, ProcessId = 200 });

        var spec = new ProcessContextSpecification<IContext<IMessage>>(guard.Object, repo.Object);
        var command = new DeleteDeploymentStepCommand { ProcessId = 100, RunbookId = 5, Ids = [77], SpaceId = 1 };

        await Should.ThrowAsync<ProcessContextMismatchException>(() =>
            spec.BeforeExecute(ContextOf(command), CancellationToken.None));
    }

    [Fact]
    public async Task ProcessContextSpecification_DeleteStep_LegacyBulkWithoutProcessId_ValidatesFoundProcessesAndPreservesMissingIds()
    {
        var guard = new Mock<IProcessContextGuard>();
        var repo = new Mock<IRepository>();
        SetupSteps(repo, new DeploymentStep { Id = 10, ProcessId = 100 });

        var spec = new ProcessContextSpecification<IContext<IMessage>>(guard.Object, repo.Object);
        var command = new DeleteDeploymentStepCommand { ProcessId = null, Ids = [10, 999], SpaceId = 1 };

        await spec.BeforeExecute(ContextOf(command), CancellationToken.None);

        guard.Verify(g => g.ResolveForWriteAsync(
            It.Is<ProcessContextRequest>(r => r.ProcessId == 100),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void UpdateDeploymentStepOrderCommandValidator_ValidatesProcessAndRunbookIds()
    {
        var validator = new UpdateDeploymentStepOrderCommandValidator();

        validator.Validate(new UpdateDeploymentStepOrderCommand
        {
            ProcessId = 1,
            StepOrders = [new StepOrderItem { StepId = 10, StepOrder = 1 }]
        }).IsValid.ShouldBeTrue();

        var zeroProcess = validator.Validate(new UpdateDeploymentStepOrderCommand
        {
            ProcessId = 0,
            StepOrders = [new StepOrderItem { StepId = 10, StepOrder = 1 }]
        });
        zeroProcess.IsValid.ShouldBeFalse();
        zeroProcess.Errors.ShouldContain(e => e.PropertyName == "ProcessId");

        var invalidRunbook = validator.Validate(new UpdateDeploymentStepOrderCommand
        {
            ProcessId = 1,
            RunbookId = 0,
            StepOrders = [new StepOrderItem { StepId = 10, StepOrder = 1 }]
        });
        invalidRunbook.IsValid.ShouldBeFalse();
        invalidRunbook.Errors.ShouldContain(e => e.PropertyName == "RunbookId");
    }

    [Theory]
    [InlineData(0, 2, "StepOrders[1].StepId")]
    [InlineData(20, 0, "StepOrders[1].StepOrder")]
    [InlineData(10, 2, "StepOrders")]
    [InlineData(20, 1, "StepOrders")]
    public void RunbookStepOrder_RequiresDistinctPositiveIdsAndPositions(int stepId, int position, string field)
    {
        var result = new UpdateDeploymentStepOrderCommandValidator().Validate(new UpdateDeploymentStepOrderCommand
        {
            ProcessId = 1,
            RunbookId = 5,
            StepOrders =
            [
                new StepOrderItem { StepId = 10, StepOrder = 1 },
                new StepOrderItem { StepId = stepId, StepOrder = position }
            ]
        });

        result.Errors.ShouldContain(e => e.PropertyName == field);
    }

    [Fact]
    public void StepOrder_OnlyRunbooksRequireANonEmptyList()
    {
        var validator = new UpdateDeploymentStepOrderCommandValidator();
        var command = new UpdateDeploymentStepOrderCommand { ProcessId = 1, StepOrders = [] };

        validator.Validate(command).IsValid.ShouldBeTrue();
        command.RunbookId = 5;
        validator.Validate(command).Errors.ShouldContain(e => e.PropertyName == "StepOrders");
    }

    [Theory]
    [InlineData(null)]
    [InlineData(5)]
    public void StepOrder_RejectsNullListsAndItems(int? runbookId)
    {
        var validator = new UpdateDeploymentStepOrderCommandValidator();
        var command = new UpdateDeploymentStepOrderCommand { ProcessId = 1, RunbookId = runbookId, StepOrders = null };

        validator.Validate(command).Errors.ShouldContain(e => e.PropertyName == "StepOrders");
        command.StepOrders = [new StepOrderItem { StepId = 10, StepOrder = 1 }, null];
        validator.Validate(command).Errors.ShouldContain(e => e.PropertyName == "StepOrders[1]");
    }

    [Fact]
    public void UpdateRunbookModel_AllowedEnvironmentIds_IsDiscoveredByProtectedEnvironmentReferences()
    {
        var declarations = MessageScopeDeclarations.ReferencesFor(typeof(UpdateRunbookCommand));
        declarations.ShouldContain(d => d.Kind == ResourceKind.Environment && d.Path == "Runbook.AllowedEnvironmentIds");

        var command = new UpdateRunbookCommand
        {
            Id = 5,
            ProjectId = 2,
            SpaceId = 1,
            Runbook = new UpdateRunbookModel
            {
                Name = "Restart",
                AllowedEnvironmentIds = [10, 20, 10, 0, -1]
            }
        };

        var references = ProtectedEnvironmentReasons.ReferencesOf(command, []).ToList();
        references.ShouldBe([(ResourceKind.Environment, 10), (ResourceKind.Environment, 20)]);
    }

    [Fact]
    public async Task UnifyResponseSpecification_Preserves503ErrorMessage_FromRunRunbookCommandHandler()
    {
        var service = new Mock<IRunbookService>();
        var command = new RunRunbookCommand { Id = 1, ProjectId = 2, SpaceId = 1, EnvironmentId = 3 };
        var dto = new RunbookRunDto { Id = 10, RunbookId = 1, State = TaskState.Failed };
        service.Setup(s => s.SubmitRunAsync(command, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookRunSubmission(dto, DispatchFailed: true));

        var receiveContext = new Mock<IReceiveContext<RunRunbookCommand>>();
        receiveContext.SetupGet(c => c.Message).Returns(command);

        var handler = new Squid.Core.Handlers.CommandHandlers.Deployments.Runbook.RunRunbookCommandHandler(service.Object);
        var response = await handler.Handle(receiveContext.Object, CancellationToken.None);

        var pipeContext = new Mock<IContext<IMessage>>();
        pipeContext.SetupProperty(c => c.Result, response);

        var unify = new UnifyResponseSpecification<IContext<IMessage>>();
        await unify.AfterExecute(pipeContext.Object, CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.ServiceUnavailable);
        response.Msg.ShouldNotBe("Success");
        response.Msg.ShouldContain("could not be dispatched");
    }

    [Theory]
    [InlineData(TaskState.Failed, false, null, true)]
    [InlineData(TaskState.Failed, false, "", true)]
    [InlineData(TaskState.Failed, true, "job-1", false)]
    [InlineData(TaskState.Failed, false, "job-1", false)]
    [InlineData(TaskState.Pending, false, "job-1", false)]
    [InlineData(TaskState.Cancelled, false, null, false)]
    public async Task SubmitRunAsync_IdempotentReplay_ClassifiesDispatchFailureConsistently(
        string taskState, bool hasStartTime, string jobId, bool expectedDispatchFailed)
    {
        var key = Guid.NewGuid();
        var runbookData = new Mock<IRunbookDataProvider>();
        var aggregateData = new Mock<IRunbookAggregateDataProvider>();
        var projectData = new Mock<IProjectDataProvider>();
        var auth = new Mock<IAuthorizationService>();
        var user = new Mock<ICurrentUser>();
        var publicationData = new Mock<IRunbookPublicationDataProvider>();
        var envData = new Mock<IEnvironmentDataProvider>();
        var machineData = new Mock<IMachineDataProvider>();
        var runData = new Mock<IRunbookRunDataProvider>();
        var taskData = new Mock<IServerTaskDataProvider>();
        var jobClient = new Mock<ISquidBackgroundJobClient>();

        user.SetupGet(u => u.Id).Returns(42);
        user.SetupGet(u => u.IsInternal).Returns(true);

        projectData.Setup(p => p.GetProjectByIdAsync(2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SquidProject { Id = 2, SpaceId = 1, ProjectGroupId = 1 });
        runbookData.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SquidRunbook { Id = 1, ProjectId = 2, SpaceId = 1, PublishedSnapshotId = 10 });
        runData.Setup(r => r.FindByIdempotencyKeyAsync(1, 42, key, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookRun
            {
                Id = 99,
                RunbookId = 1,
                SnapshotId = 10,
                ServerTaskId = 500,
                ProjectId = 2,
                SpaceId = 1,
                EnvironmentId = 3,
                InitiatedBy = 42,
                IdempotencyKey = key,
                Task = new SquidServerTask
                {
                    Id = 500,
                    State = taskState,
                    StartTime = hasStartTime ? DateTimeOffset.UtcNow : null,
                    JobId = jobId
                }
            });
        publicationData.Setup(p => p.GetPublishedAsync(1, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookPublishedSnapshotDto { Id = 10, Version = 1 });

        var service = new RunbookService(
            runbookData.Object, aggregateData.Object, projectData.Object, auth.Object, user.Object,
            publicationData.Object, envData.Object, machineData.Object, runData.Object, taskData.Object, jobClient.Object);

        var submission = await service.SubmitRunAsync(new RunRunbookCommand
        {
            Id = 1,
            ProjectId = 2,
            SpaceId = 1,
            EnvironmentId = 3,
            ExpectedSnapshotId = 10,
            IdempotencyKey = key
        });

        submission.DispatchFailed.ShouldBe(expectedDispatchFailed);
        submission.Run.Id.ShouldBe(99);
        submission.Run.State.ShouldBe(taskState);
    }

    private static IContext<IMessage> ContextOf(IMessage message)
    {
        var context = new Mock<IContext<IMessage>>();
        context.SetupGet(c => c.Message).Returns(message);
        return context.Object;
    }

    private static void SetupSteps(Mock<IRepository> repo, params DeploymentStep[] steps)
    {
        repo.Setup(r => r.QueryNoTracking<DeploymentStep>(It.IsAny<Expression<Func<DeploymentStep, bool>>>()))
            .Returns((Expression<Func<DeploymentStep, bool>> predicate) =>
                (predicate == null ? steps.AsQueryable() : steps.AsQueryable().Where(predicate)).BuildMock());
    }
}
