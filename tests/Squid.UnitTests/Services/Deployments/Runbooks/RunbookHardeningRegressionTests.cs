using System.Linq;
using System.Net;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Api.OpenApi;
using Squid.Api.Routing;
using Squid.Core.Middlewares.ProcessContext;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.LiveEvents;
using Squid.Core.Settings.Mcp;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Response;
using Squid.UnitTests.OpenApi;
using Squid.UnitTests.Services.Deployments.ServerTask;
using Squid.UnitTests.Services.LiveEvents;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookHardeningRegressionTests
{
    [Theory]
    [InlineData(default(HttpStatusCode), true)]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.Created, true)]
    [InlineData(HttpStatusCode.Accepted, true)]
    [InlineData(HttpStatusCode.NoContent, true)]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.ServiceUnavailable, false)]
    public void EnvelopeData_IsSuccess_AcceptsAll2xxIncludingAccepted(HttpStatusCode code, bool expected)
    {
        EnvelopeData.IsSuccess(new SquidResponse { Code = code }).ShouldBe(expected);
    }

    [Fact]
    public void PermissionsFilter_EmitsInRunbookContextForSharedStepCommands()
    {
        var operation = new OpenApiOperation();
        var description = FakeApiDescriptions.Of("POST", "api/v2/deployment-processes/{processId}/steps", typeof(CreateDeploymentStepCommand));
        var filter = new PermissionsFilter(FakeApiDescriptions.Messages());
        var context = new Swashbuckle.AspNetCore.SwaggerGen.OperationFilterContext(description, null!, null!, null!);

        filter.Apply(operation, context);

        var entry = ((OpenApiArray)operation.Extensions[PermissionsFilter.Extension]).Cast<OpenApiObject>().Single();
        ((OpenApiString)entry["name"]).Value.ShouldBe(nameof(Permission.ProcessEdit));
        ((OpenApiString)entry["inRunbookContext"]).Value.ShouldBe(nameof(Permission.RunbookEdit));
    }

    [Fact]
    public async Task ProcessContextSpecification_RejectsCrossContextStepUpdateBeforeDryRun()
    {
        var guard = new Mock<IProcessContextGuard>();
        guard.Setup(g => g.ResolveForWriteAsync(
                It.Is<ProcessContextRequest>(r => r.ProcessId == 50 && r.RunbookId == 10 && r.SpaceId == 1),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ProcessContextMismatchException("mismatch"));

        var repo = new Mock<IRepository>();
        var steps = new[] { new DeploymentStep { Id = 77, ProcessId = 50 } };
        repo.Setup(r => r.QueryNoTracking<DeploymentStep>(It.IsAny<System.Linq.Expressions.Expression<Func<DeploymentStep, bool>>>()))
            .Returns((System.Linq.Expressions.Expression<Func<DeploymentStep, bool>> predicate) =>
                (predicate == null ? steps.AsQueryable() : steps.AsQueryable().Where(predicate)).BuildMock());

        var spec = new ProcessContextSpecification<IContext<IMessage>>(guard.Object, repo.Object);
        var command = new UpdateDeploymentStepCommand { Id = 77, SpaceId = 1, RunbookId = 10, Step = new CreateOrUpdateDeploymentStepModel() };
        var context = new Mock<IContext<IMessage>>();
        context.SetupGet(c => c.Message).Returns(command);

        spec.ShouldExecute(context.Object, CancellationToken.None).ShouldBeTrue();
        await Should.ThrowAsync<ProcessContextMismatchException>(() => spec.BeforeExecute(context.Object, CancellationToken.None));
    }

    [Fact]
    public async Task ServerTaskProgressWaiter_ChecksRunbookAccessOnlyOnceAcrossPollTicks()
    {
        var task = new Squid.Core.Persistence.Entities.Deployments.ServerTask
        {
            Id = 500,
            State = TaskState.Executing,
            ServerTaskType = RunbookTaskTypes.Runbook
        };
        var taskProvider = new Mock<IServerTaskDataProvider>();
        var pollCount = 0;
        taskProvider.Setup(p => p.GetServerTaskByIdNoTrackingAsync(500, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                pollCount++;
                return new Squid.Core.Persistence.Entities.Deployments.ServerTask
                {
                    Id = 500,
                    State = pollCount >= 3 ? TaskState.Success : TaskState.Executing,
                    ServerTaskType = RunbookTaskTypes.Runbook
                };
            });

        var logProvider = new Mock<IServerTaskLogDataProvider>();
        logProvider.Setup(p => p.GetLogsByTaskIdAfterSequenceAsync(500, It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        logProvider.Setup(p => p.GetLatestLogsByTaskAsync(500, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var activityProvider = new Mock<IActivityLogDataProvider>();
        activityProvider.Setup(p => p.GetTreeByTaskIdAsync(500, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        activityProvider.Setup(p => p.GetRunningNodesAsync(500, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var stepReader = new Mock<IServerTaskStepReader>();
        stepReader.Setup(r => r.ReadAsync(500, It.IsAny<IReadOnlyCollection<ActivityLog>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var guard = new Mock<IRunbookTaskAccessGuard>();

        var waiter = new ServerTaskProgressWaiter(
            taskProvider.Object,
            logProvider.Object,
            activityProvider.Object,
            stepReader.Object,
            new ServerTaskProgressWaitSetting { OutcomeSettleMilliseconds = 0 },
            new McpSetting(),
            TaskPulseFakes.PulsesOver(taskProvider.Object, logProvider.Object, activityProvider.Object),
            new LiveSignal(new FakeLiveRelay()),
            new LiveEventSetting { FallbackReadMilliseconds = 10, MinReadGapMilliseconds = 1 },
            new CallProgress(),
            runbookTaskAccessGuard: guard.Object);

        var update = await waiter.WaitAsync(new WaitServerTaskProgressRequest { TaskId = 500, WaitSeconds = 5 });

        update.ShouldNotBeNull();
        update.State.ShouldBe(TaskState.Success);
        pollCount.ShouldBeGreaterThanOrEqualTo(3);
        guard.Verify(g => g.EnsureCanViewAsync(It.IsAny<Squid.Core.Persistence.Entities.Deployments.ServerTask>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
