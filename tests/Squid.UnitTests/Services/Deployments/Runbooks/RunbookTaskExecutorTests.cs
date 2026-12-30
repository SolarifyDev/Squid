using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Planning;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Runbooks;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Cancel;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Core.Services.Spaces;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Deployments.Variable;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using SquidProject = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookTaskExecutorTests
{
    private readonly Mock<IRunbookRunDataProvider> _runs = new();
    private readonly Mock<IRunbookPublicationDataProvider> _publications = new();
    private readonly Mock<IProjectDataProvider> _projects = new();
    private readonly Mock<IEnvironmentDataProvider> _environments = new();
    private readonly Mock<IMachineDataProvider> _machines = new();
    private readonly Mock<IDeploymentVariableResolver> _variableResolver = new();
    private readonly Mock<ITransportRegistry> _transports = new();
    private readonly Mock<IActionHandlerRegistry> _handlers = new();
    private readonly Mock<IDeploymentLifecycle> _lifecycle = new();
    private readonly Mock<IDeploymentLogWriter> _logWriter = new();
    private readonly Mock<IServerTaskService> _serverTaskService = new();
    private readonly Mock<IRunbookDataProvider> _runbooks = new();
    private readonly Mock<IServerTaskDataProvider> _tasks = new();
    private readonly Mock<IServerTaskLeaseKeeper> _leases = new();
    private readonly Mock<ITaskCancellationRegistry> _registry = new();
    private readonly Mock<IServerTaskCancelWatcher> _cancelWatcher = new();
    private readonly Mock<IDeploymentCheckpointService> _checkpoints = new();
    private readonly Mock<IInFlightScriptCanceller> _scripts = new();
    private readonly Mock<ISquidBackgroundJobClient> _jobs = new();
    private readonly Mock<ISpaceDataProvider> _spaces = new();

    public RunbookTaskExecutorTests()
    {
        var lease = new Mock<IServerTaskLease>();
        lease.SetupGet(l => l.LostToken).Returns(CancellationToken.None);
        lease.SetupGet(l => l.IsLost).Returns(false);
        _leases.Setup(l => l.Start(It.IsAny<int>(), It.IsAny<string>())).Returns(lease.Object);

        _registry.Setup(r => r.Register(It.IsAny<int>())).Returns(() => new CancellationTokenSource());
        _cancelWatcher.Setup(w => w.Start(It.IsAny<int>(), It.IsAny<Action>())).Returns(Mock.Of<IAsyncDisposable>());
        _scripts.Setup(s => s.TryCancelAllAndClearAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _runs.Setup(r => r.FailExecutionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _spaces.Setup(s => s.GetByIdAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Space { Id = 1, Name = "Default" });
    }

    [Fact]
    public async Task ProcessAsync_SkipsNonRunbookOrNonPendingTasks()
    {
        _runs.Setup(r => r.GetByServerTaskIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookRun { ServerTaskId = 10, Task = new ServerTaskEntity { Id = 10, ServerTaskType = "Deploy", State = TaskState.Pending } });

        await CreateExecutor().ProcessAsync(10, CancellationToken.None);

        _serverTaskService.Verify(
            s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_ReschedulesWhenConcurrencySlotIsOccupied()
    {
        var run = CreatePendingRun(taskId: 42);
        _runs.Setup(r => r.GetByServerTaskIdAsync(42, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _serverTaskService
            .Setup(s => s.TransitionStateAsync(42, TaskState.Pending, TaskState.Executing, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ConcurrencySlotOccupiedException("runbook:1:env-3"));
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskEntity { Id = 42, State = TaskState.Pending });
        _jobs.Setup(j => j.Schedule(It.IsAny<System.Linq.Expressions.Expression<Func<IRunbookTaskExecutor, Task>>>(), DeploymentPipelineRunner.ConcurrencyRequeueDelay, "default"))
            .Returns("retry-job-1");

        await CreateExecutor().ProcessAsync(42, CancellationToken.None);

        _tasks.Verify(t => t.SetJobIdAsync(42, "retry-job-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_FailsAndDeletesCheckpoint_WhenProjectOrEnvironmentWasDeleted()
    {
        var run = CreatePendingRun(taskId: 50);
        _runs.Setup(r => r.GetByServerTaskIdAsync(50, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _runbooks.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Runbook { Id = 1, ProjectId = 2, SpaceId = 1, Name = "Restart", AllowedEnvironmentIds = [] });
        _projects.Setup(p => p.GetProjectByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync((SquidProject)null);

        await CreateExecutor().ProcessAsync(50, CancellationToken.None);

        _runs.Verify(r => r.FailExecutionAsync(
            50,
            It.IsAny<string>(),
            It.Is<string>(msg => msg.Contains("no longer exists")),
            It.IsAny<CancellationToken>()), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(50, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_LeavesTaskActiveAndRetainsCheckpoint_WhenAgentStopIsUnconfirmed()
    {
        var run = CreatePendingRun(taskId: 60);
        _runs.Setup(r => r.GetByServerTaskIdAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _runbooks.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Runbook { Id = 1, ProjectId = 2, SpaceId = 1, Name = "Restart", AllowedEnvironmentIds = [] });
        _projects.Setup(p => p.GetProjectByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync((SquidProject)null);
        _scripts.Setup(s => s.TryCancelAllAndClearAsync(60, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await CreateExecutor().ProcessAsync(60, CancellationToken.None);

        _runs.Verify(r => r.FailExecutionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpoints.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_ResolvesVariablesAndBuiltIns_AndExecutesServerOnlyRunbookThroughSharedPhases()
    {
        var run = CreatePendingRun(taskId: 70);
        var runbook = new Runbook { Id = 1, ProjectId = 2, SpaceId = 1, Name = "Health Check", ProcessId = 11, VariableSetId = 22, AllowedEnvironmentIds = [] };
        var project = new SquidProject { Id = 2, SpaceId = 1, Name = "Billing", VariableSetId = 20 };
        var env = new DeploymentEnvironment { Id = 3, SpaceId = 1, Name = "Prod" };

        _runs.Setup(r => r.GetByServerTaskIdAsync(70, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _runbooks.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>())).ReturnsAsync(runbook);
        _projects.Setup(p => p.GetProjectByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(project);
        _environments.Setup(e => e.GetEnvironmentByIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(env);
        _variableResolver.Setup(v => v.ResolveRunbookVariablesAsync(project, runbook, It.IsAny<CancellationToken>()))
            .ReturnsAsync([new VariableDto { Name = "CustomKey", Value = "CustomVal" }]);

        var stepHandler = new Mock<IActionHandler>();
        stepHandler.SetupGet(h => h.ExecutionScope).Returns(ExecutionScope.StepLevel);
        _handlers.Setup(h => h.Resolve(It.IsAny<Squid.Message.Models.Deployments.Process.DeploymentActionDto>())).Returns(stepHandler.Object);
        _handlers.Setup(h => h.ResolveScope(It.IsAny<Squid.Message.Models.Deployments.Process.DeploymentActionDto>())).Returns(ExecutionScope.StepLevel);

        _publications.Setup(p => p.GetPublishedDataAsync(1, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookPublishedSnapshotData(
                new RunbookPublishedSnapshotDto { Id = 5, RunbookId = 1, Version = 3 },
                new DeploymentProcessSnapshotDataDto
                {
                    StepSnapshots =
                    [
                        new DeploymentStepSnapshotDataDto
                        {
                            Id = 100,
                            StepOrder = 1,
                            Name = "Server Step",
                            Condition = "Success",
                            Properties = new Dictionary<string, string>
                            {
                                [SpecialVariables.Step.RunOnServer] = "true"
                            },
                            ActionSnapshots =
                            [
                                new DeploymentActionSnapshotDataDto
                                {
                                    Id = 200,
                                    ActionOrder = 1,
                                    Name = "Run Script",
                                    ActionType = SpecialVariables.ActionTypes.Script,
                                    Properties = new Dictionary<string, string>
                                    {
                                        [SpecialVariables.Action.ScriptBody] = "echo ok"
                                    }
                                }
                            ]
                        }
                    ]
                }));

        DeploymentTaskContext capturedContext = null;
        _lifecycle.Setup(l => l.Initialize(It.IsAny<DeploymentTaskContext>()))
            .Callback<DeploymentTaskContext>(ctx => capturedContext = ctx);

        await CreateExecutor().ProcessAsync(70, CancellationToken.None);

        capturedContext.ShouldNotBeNull();
        capturedContext.IsServerOnlyDeployment.ShouldBeTrue();
        capturedContext.Variables.ShouldContain(v => v.Name == "CustomKey" && v.Value == "CustomVal");
        capturedContext.Variables.ShouldContain(v => v.Name == SpecialVariables.Runbook.Name && v.Value == "Health Check");
        capturedContext.Variables.ShouldContain(v => v.Name == SpecialVariables.Runbook.SnapshotVersion && v.Value == "3");
        capturedContext.Variables.ShouldContain(v => v.Name == SpecialVariables.Project.Name && v.Value == "Billing");
        capturedContext.Variables.ShouldContain(v => v.Name == SpecialVariables.Environment.Name && v.Value == "Prod");

        stepHandler.Verify(h => h.ExecuteStepLevelAsync(It.IsAny<StepActionContext>(), It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(
            s => s.TransitionStateAsync(70, TaskState.Executing, TaskState.Success, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _logWriter.Verify(w => w.FlushAsync(CancellationToken.None), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(70, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_FailsAndLogsPreSetupError_WhenSpaceWasDeleted()
    {
        var run = CreatePendingRun(taskId: 71);
        _runs.Setup(r => r.GetByServerTaskIdAsync(71, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _spaces.Setup(s => s.GetByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync((Space)null);

        await CreateExecutor().ProcessAsync(71, CancellationToken.None);

        _runs.Verify(r => r.FailExecutionAsync(
            71,
            It.IsAny<string>(),
            It.Is<string>(msg => msg.Contains("space no longer exists")),
            It.IsAny<CancellationToken>()), Times.Once);
        _logWriter.Verify(w => w.AddLogAsync(
            71,
            1,
            ServerTaskLogCategory.Error,
            It.Is<string>(msg => msg.Contains("space no longer exists")),
            It.IsAny<string>(),
            null,
            It.IsAny<DateTimeOffset?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _logWriter.Verify(w => w.FlushAsync(CancellationToken.None), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(71, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_ReturnsWithoutFailingOrDeletingCheckpoint_WhenLeaseIsLost()
    {
        var run = CreatePendingRun(taskId: 72);
        var lostCts = new CancellationTokenSource();
        var lease = new Mock<IServerTaskLease>();
        lease.SetupGet(l => l.LostToken).Returns(lostCts.Token);
        lease.SetupGet(l => l.IsLost).Returns(true);
        _leases.Setup(l => l.Start(72, It.IsAny<string>())).Returns(lease.Object);

        _runs.Setup(r => r.GetByServerTaskIdAsync(72, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _runbooks.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(lostCts.Token));

        await CreateExecutor().ProcessAsync(72, CancellationToken.None);

        _scripts.Verify(s => s.TryCancelAllAndClearAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _runs.Verify(r => r.FailExecutionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpoints.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_TransitionsCancellingToCancelled_WhenUserCancelRacedFailure()
    {
        var run = CreatePendingRun(taskId: 73);
        string claimedOwner = null;
        _runs.Setup(r => r.GetByServerTaskIdAsync(73, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _serverTaskService
            .Setup(s => s.TransitionStateAsync(73, TaskState.Pending, TaskState.Executing, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, string, string, CancellationToken>((_, _, _, owner, _) => claimedOwner = owner)
            .Returns(Task.CompletedTask);
        _runbooks.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        _runs.Setup(r => r.FailExecutionAsync(73, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _tasks.Setup(t => t.GetServerTaskByIdNoTrackingAsync(73, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ServerTaskEntity { Id = 73, State = TaskState.Cancelling, LeaseOwner = claimedOwner });

        await CreateExecutor().ProcessAsync(73, CancellationToken.None);

        _serverTaskService.Verify(
            s => s.TransitionStateAsync(73, TaskState.Cancelling, TaskState.Cancelled, claimedOwner, It.IsAny<CancellationToken>()),
            Times.Once);
        _logWriter.Verify(w => w.AddLogAsync(
            73,
            1,
            ServerTaskLogCategory.Warning,
            "Task was cancelled",
            It.IsAny<string>(),
            null,
            It.IsAny<DateTimeOffset?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(73, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_ExecutesTargetAction_AndFailsWhenNonRequiredActionSetsFailureEncountered()
    {
        var run = CreatePendingRun(taskId: 74);
        var runbook = new Runbook { Id = 1, ProjectId = 2, SpaceId = 1, Name = "Restart", ProcessId = 11, VariableSetId = 22, AllowedEnvironmentIds = [] };
        var project = new SquidProject { Id = 2, SpaceId = 1, Name = "Billing", VariableSetId = 20 };
        var env = new DeploymentEnvironment { Id = 3, SpaceId = 1, Name = "Prod" };
        var machine = new Machine
        {
            Id = 9,
            Name = "ssh-node-1",
            SpaceId = 1,
            EnvironmentIds = "[3]",
            Roles = "[\"web\"]",
            HealthStatus = MachineHealthStatus.Healthy,
            Endpoint = "{\"CommunicationStyle\":\"Ssh\",\"Host\":\"10.0.0.1\"}"
        };

        var strategy = new Mock<IExecutionStrategy>();
        strategy.Setup(s => s.ExecuteScriptAsync(It.IsAny<ScriptExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScriptExecutionResult { Success = false, ExitCode = 1, LogLines = ["boom"] });
        var variablesContributor = new Mock<IEndpointVariableContributor>();
        variablesContributor.Setup(v => v.ParseResourceReferences(It.IsAny<string>())).Returns(new EndpointResourceReferences());
        variablesContributor.Setup(v => v.ContributeVariables(It.IsAny<EndpointContext>())).Returns([]);
        variablesContributor.Setup(v => v.ContributeAdditionalVariablesAsync(It.IsAny<DeploymentProcessSnapshotDto>(), It.IsAny<Squid.Core.Persistence.Entities.Deployments.Release>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var transport = new Mock<IDeploymentTransport>();
        transport.SetupGet(t => t.CommunicationStyle).Returns(CommunicationStyle.Ssh);
        transport.SetupGet(t => t.Strategy).Returns(strategy.Object);
        transport.SetupGet(t => t.Variables).Returns(variablesContributor.Object);
        transport.SetupGet(t => t.Capabilities).Returns(new TransportCapabilities());
        _transports.Setup(t => t.Resolve(CommunicationStyle.Ssh)).Returns(transport.Object);

        _runs.Setup(r => r.GetByServerTaskIdAsync(74, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _runbooks.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>())).ReturnsAsync(runbook);
        _projects.Setup(p => p.GetProjectByIdAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(project);
        _environments.Setup(e => e.GetEnvironmentByIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(env);
        _machines.Setup(m => m.GetMachinesInSpaceInListOrderAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync([machine]);
        _variableResolver.Setup(v => v.ResolveRunbookVariablesAsync(project, runbook, It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var handler = new RunScriptActionHandler(new Mock<IGitScriptSourceReader>(MockBehavior.Strict).Object);
        _handlers.Setup(h => h.Resolve(It.IsAny<Squid.Message.Models.Deployments.Process.DeploymentActionDto>())).Returns(handler);
        _handlers.Setup(h => h.ResolveScope(It.IsAny<Squid.Message.Models.Deployments.Process.DeploymentActionDto>())).Returns(ExecutionScope.TargetLevel);

        _publications.Setup(p => p.GetPublishedDataAsync(1, 5, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RunbookPublishedSnapshotData(
                new RunbookPublishedSnapshotDto { Id = 5, RunbookId = 1, Version = 1 },
                new DeploymentProcessSnapshotDataDto
                {
                    StepSnapshots =
                    [
                        new DeploymentStepSnapshotDataDto
                        {
                            Id = 100,
                            StepOrder = 1,
                            Name = "Restart Web",
                            Condition = "Success",
                            IsRequired = false,
                            Properties = new Dictionary<string, string> { [SpecialVariables.Step.TargetRoles] = "web" },
                            ActionSnapshots =
                            [
                                new DeploymentActionSnapshotDataDto
                                {
                                    Id = 200,
                                    ActionOrder = 1,
                                    Name = "Run Script",
                                    ActionType = SpecialVariables.ActionTypes.Script,
                                    IsRequired = false,
                                    Properties = new Dictionary<string, string> { [SpecialVariables.Action.ScriptBody] = "exit 1" }
                                }
                            ]
                        }
                    ]
                }));

        await CreateExecutor(useRealRenderer: true).ProcessAsync(74, CancellationToken.None);

        strategy.Verify(s => s.ExecuteScriptAsync(It.Is<ScriptExecutionRequest>(r => r.RequireStrictStopProof && r.RetainTicketOnTimeout && r.Machine.Id == 9), It.IsAny<CancellationToken>()), Times.Once);
        _runs.Verify(r => r.FailExecutionAsync(74, It.IsAny<string>(), "One or more Runbook actions failed.", It.IsAny<CancellationToken>()), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(74, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_ReportsTimeoutMessage_WhenExecutionTimeoutExpires()
    {
        var run = CreatePendingRun(taskId: 75);
        _runs.Setup(r => r.GetByServerTaskIdAsync(75, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _runbooks.Setup(r => r.GetRunbookByIdAndProjectAsync(1, 2, It.IsAny<CancellationToken>()))
            .Returns(async (int _, int _, CancellationToken ct) =>
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                return new Runbook { Id = 1, ProjectId = 2, SpaceId = 1 };
            });

        await CreateExecutor(executionTimeout: TimeSpan.FromMilliseconds(30)).ProcessAsync(75, CancellationToken.None);

        _runs.Verify(r => r.FailExecutionAsync(75, It.IsAny<string>(), "Runbook execution timed out.", It.IsAny<CancellationToken>()), Times.Once);
        _logWriter.Verify(w => w.AddLogAsync(
            75,
            1,
            ServerTaskLogCategory.Error,
            "Runbook execution timed out.",
            It.IsAny<string>(),
            null,
            It.IsAny<DateTimeOffset?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _checkpoints.Verify(c => c.DeleteAsync(75, CancellationToken.None), Times.Once);
    }

    [Fact]
    public async Task ProcessAsync_CancelsPostFailureCleanupPromptly_WhenLeaseIsLostDuringScriptCancel()
    {
        var run = CreatePendingRun(taskId: 76);
        using var lostCts = new CancellationTokenSource();
        var isLost = false;
        var lease = new Mock<IServerTaskLease>();
        lease.SetupGet(l => l.LostToken).Returns(() => lostCts.Token);
        lease.SetupGet(l => l.IsLost).Returns(() => isLost);
        _leases.Setup(l => l.Start(76, It.IsAny<string>())).Returns(lease.Object);

        _runs.Setup(r => r.GetByServerTaskIdAsync(76, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _spaces.Setup(s => s.GetByIdAsync(1, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

        var cancelStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observedCancelToken = CancellationToken.None;
        _scripts.Setup(s => s.TryCancelAllAndClearAsync(76, It.IsAny<CancellationToken>()))
            .Returns<int, CancellationToken>(async (_, ct) =>
            {
                observedCancelToken = ct;
                cancelStarted.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return false;
            });

        var runTask = CreateExecutor().ProcessAsync(76, CancellationToken.None);

        await cancelStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        observedCancelToken.CanBeCanceled.ShouldBeTrue();
        observedCancelToken.IsCancellationRequested.ShouldBeFalse();

        isLost = true;
        lostCts.Cancel();

        await runTask.WaitAsync(TimeSpan.FromSeconds(5));

        observedCancelToken.IsCancellationRequested.ShouldBeTrue();
        _runs.Verify(r => r.FailExecutionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpoints.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProcessAsync_WhenCleanupTimesOutWithLeaseHeld_ReturnsCleanlyWithoutDeletingCheckpoints()
    {
        var run = CreatePendingRun(taskId: 77);
        _runs.Setup(r => r.GetByServerTaskIdAsync(77, It.IsAny<CancellationToken>())).ReturnsAsync(run);
        _spaces.Setup(s => s.GetByIdAsync(1, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("boom"));

        var observedCancelToken = CancellationToken.None;
        _scripts.Setup(s => s.TryCancelAllAndClearAsync(77, It.IsAny<CancellationToken>()))
            .Returns<int, CancellationToken>(async (_, ct) =>
            {
                observedCancelToken = ct;
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                return false;
            });

        await CreateExecutor(cleanupTimeout: TimeSpan.FromMilliseconds(30))
            .ProcessAsync(77, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(5));

        observedCancelToken.IsCancellationRequested.ShouldBeTrue();
        _runs.Verify(r => r.FailExecutionAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _serverTaskService.Verify(
            s => s.TransitionStateAsync(77, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _checkpoints.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private RunbookTaskExecutor CreateExecutor(bool useRealRenderer = false, TimeSpan? executionTimeout = null, TimeSpan? cleanupTimeout = null)
    {
        var endpointBuilder = new Mock<IEndpointContextBuilder>();
        endpointBuilder.Setup(b => b.BuildAsync(It.IsAny<Machine>(), It.IsAny<IEndpointVariableContributor>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Machine m, IEndpointVariableContributor _, CancellationToken _) => new EndpointContext { EndpointJson = m.Endpoint });

        var prepareTargets = new PrepareTargetsPhase(
            _transports.Object,
            endpointBuilder.Object,
            Mock.Of<IDeploymentAccountDataProvider>());
        var announceSetup = new AnnounceSetupPhase(_lifecycle.Object);
        var planDeployment = new PlanDeploymentPhase(Mock.Of<IDeploymentPlanner>());
        var rendererRegistry = useRealRenderer
            ? Squid.UnitTests.Services.Deployments.Execution.Rendering.TestIntentRendererRegistry.Create()
            : Mock.Of<IIntentRendererRegistry>();
        var executeSteps = new ExecuteStepsPhase(
            _handlers.Object,
            _lifecycle.Object,
            Mock.Of<IDeploymentInterruptionService>(),
            _checkpoints.Object,
            _serverTaskService.Object,
            _transports.Object,
            Mock.Of<IExternalFeedDataProvider>(),
            Mock.Of<Squid.Core.Services.DeploymentExecution.Packages.IPackageAcquisitionService>(),
            new ServiceMessageParser(),
            rendererRegistry,
            Mock.Of<IVariableEncryptionService>());

        return new RunbookTaskExecutor(
            _runs.Object,
            _publications.Object,
            _projects.Object,
            _environments.Object,
            _machines.Object,
            _variableResolver.Object,
            _transports.Object,
            _handlers.Object,
            new Lazy<IAtRestSecretProtector>(() => Mock.Of<IAtRestSecretProtector>()),
            prepareTargets,
            announceSetup,
            planDeployment,
            executeSteps,
            _lifecycle.Object,
            _logWriter.Object,
            _serverTaskService.Object,
            _runbooks.Object,
            _tasks.Object,
            _leases.Object,
            _registry.Object,
            _cancelWatcher.Object,
            _checkpoints.Object,
            _scripts.Object,
            _jobs.Object,
            _spaces.Object)
        {
            ExecutionTimeout = executionTimeout ?? DeploymentPipelineRunner.ResolveDeploymentTimeout(),
            CleanupTimeout = cleanupTimeout ?? TimeSpan.FromSeconds(90)
        };
    }

    private static RunbookRun CreatePendingRun(int taskId) => new()
    {
        Id = 1000 + taskId,
        RunbookId = 1,
        SnapshotId = 5,
        ProjectId = 2,
        SpaceId = 1,
        EnvironmentId = 3,
        ServerTaskId = taskId,
        Task = new ServerTaskEntity
        {
            Id = taskId,
            ServerTaskType = RunbookTaskTypes.Runbook,
            State = TaskState.Pending,
            SpaceId = 1,
            ProjectId = 2,
            EnvironmentId = 3
        }
    };
}
