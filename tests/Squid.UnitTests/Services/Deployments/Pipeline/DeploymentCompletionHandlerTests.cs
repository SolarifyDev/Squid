using System;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.DeploymentCompletions;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.Pipeline;

public class DeploymentCompletionHandlerTests
{
    private readonly Mock<IGenericDataProvider> _genericDataProvider = new();
    private readonly Mock<IServerTaskService> _serverTaskService = new();
    private readonly Mock<IDeploymentDataProvider> _deploymentDataProvider = new();
    private readonly Mock<IDeploymentCompletionDataProvider> _completionDataProvider = new();
    private readonly Mock<IAutoDeployService> _autoDeployService = new();
    private readonly Mock<IDeploymentCheckpointService> _checkpointService = new();
    private readonly DeploymentCompletionHandler _sut;

    public DeploymentCompletionHandlerTests()
    {
        _genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<CancellationToken, Task>, CancellationToken>(async (action, ct) => await action(ct));

        _deploymentDataProvider.Setup(d => d.GetDeploymentByIdAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Deployment { Id = 1, SpaceId = 1 });

        _sut = new DeploymentCompletionHandler(_genericDataProvider.Object, _serverTaskService.Object, _deploymentDataProvider.Object, _completionDataProvider.Object, _autoDeployService.Object, _checkpointService.Object);
    }

    // ========== OnFailureAsync ==========

    [Fact]
    public async Task OnFailure_TransitionsExecutingToFailed()
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnFailureAsync(ctx, new Exception("test error"), CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Executing, TaskState.Failed, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
    }

    // Used to pin Cancelling -> Failed. That ended a user's cancel Failed (and left agent scripts running) whenever the failure path was reached with a
    // Cancelling row (a FailureEncountered batch or a non-resumable timeout racing a cancel that had not reached this run's token). The user's cancel now wins here.
    [Fact]
    public async Task OnFailure_WhenTheRowIsCancelling_CompletesTheCancelInstead_ScriptsFirst()
    {
        var order = new List<string>();
        var canceller = new Mock<IInFlightScriptCanceller>();
        canceller.Setup(c => c.CancelAllAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("cancel-scripts")).Returns(Task.CompletedTask);
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Cancelling });
        _serverTaskService.Setup(s => s.TransitionStateAsync(1, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback<int, string, string, string, CancellationToken>((_, from, to, _, _) => order.Add($"{from}->{to}")).Returns(Task.CompletedTask);
        _checkpointService.Setup(c => c.DeleteAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("delete-checkpoint")).Returns(Task.CompletedTask);
        var sut = new DeploymentCompletionHandler(_genericDataProvider.Object, _serverTaskService.Object, _deploymentDataProvider.Object, _completionDataProvider.Object, _autoDeployService.Object, _checkpointService.Object, canceller.Object);

        await sut.OnFailureAsync(new DeploymentTaskContext { ServerTaskId = 1, Deployment = new Deployment { Id = 1 } }, new Exception("test error"), CancellationToken.None);

        order.ShouldBe(["cancel-scripts", "Cancelling->Cancelled", "delete-checkpoint"]);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.Is<DeploymentCompletion>(dc => dc.State == TaskState.Failed), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnFailure_RecordsCompletionAsFailed()
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnFailureAsync(ctx, new Exception("test error"), CancellationToken.None);

        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.Is<DeploymentCompletion>(dc => dc.State == TaskState.Failed), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnFailure_CleansUpCheckpoint()
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnFailureAsync(ctx, new Exception("test error"), CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    // The single place enforcing "a task that reaches Cancelled has no agent script left running": whatever the observer decided when its token
    // fired, the scripts still recorded in flight are cancelled before the state is written and before the checkpoint holding them is deleted.
    [Fact]
    public async Task OnCancelled_CancelsTheInFlightAgentScripts_BeforeTheStateWriteAndTheCheckpointDelete()
    {
        var order = new List<string>();
        var canceller = new Mock<IInFlightScriptCanceller>();
        canceller.Setup(c => c.CancelAllAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("cancel-scripts")).Returns(Task.CompletedTask);
        _serverTaskService.Setup(s => s.TransitionStateAsync(1, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("transition")).Returns(Task.CompletedTask);
        _checkpointService.Setup(c => c.DeleteAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("delete-checkpoint")).Returns(Task.CompletedTask);
        var sut = new DeploymentCompletionHandler(_genericDataProvider.Object, _serverTaskService.Object, _deploymentDataProvider.Object, _completionDataProvider.Object, _autoDeployService.Object, _checkpointService.Object, canceller.Object);

        await sut.OnCancelledAsync(new DeploymentTaskContext { ServerTaskId = 1 }, CancellationToken.None);

        order.ShouldBe(["cancel-scripts", "transition", "delete-checkpoint"]);
    }

    // ========== OnCancelledAsync ==========

    [Fact]
    public async Task OnCancelled_TransitionsCancellingToCancelled()
    {
        var ctx = CreateContext();

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Cancelling, TaskState.Cancelled, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCancelled_RecordsCompletionAsFailed()
    {
        var ctx = CreateContext();

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.Is<DeploymentCompletion>(dc => dc.State == TaskState.Failed), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCancelled_CleansUpCheckpoint()
    {
        var ctx = CreateContext();

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCancelled_Executing_TransitionsThroughCancellingInOrder()
    {
        var ctx = CreateContext();
        var transitions = new List<string>();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });
        _serverTaskService.Setup(s => s.TransitionStateAsync(ctx.ServerTaskId, It.IsAny<string>(), It.IsAny<string>(), ctx.LeaseOwner, It.IsAny<CancellationToken>()))
            .Callback<int, string, string, string, CancellationToken>((_, from, to, _, _) => transitions.Add($"{from}->{to}"))
            .Returns(Task.CompletedTask);

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        transitions.ShouldBe(new[] { "Executing->Cancelling", "Cancelling->Cancelled" });
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(TaskState.Pending)]
    [InlineData(TaskState.Paused)]
    [InlineData(TaskState.Cancelling)]
    public async Task OnCancelled_NotExecuting_TransitionsDirectlyToCancelled(string currentState)
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = currentState });

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, currentState, TaskState.Cancelled, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(TaskState.Success)]
    [InlineData(TaskState.Failed)]
    [InlineData(TaskState.Cancelled)]
    [InlineData(TaskState.TimedOut)]
    [InlineData("cancelled")]
    public async Task OnCancelled_TerminalTask_DoesNotRepeatCompletion(string currentState)
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = currentState });

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnCancelled_CalledTwice_RecordsCompletionOnce()
    {
        var ctx = CreateContext();
        var task = new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing };
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(task);
        _serverTaskService.Setup(s => s.TransitionStateAsync(ctx.ServerTaskId, It.IsAny<string>(), It.IsAny<string>(), ctx.LeaseOwner, It.IsAny<CancellationToken>()))
            .Callback<int, string, string, string, CancellationToken>((_, _, to, _, _) => task.State = to)
            .Returns(Task.CompletedTask);

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);
        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        task.State.ShouldBe(TaskState.Cancelled);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCancelled_DeploymentNotLoaded_ResolvesByTaskAndRecordsCompletion()
    {
        var ctx = new DeploymentTaskContext { ServerTaskId = 7 };
        _deploymentDataProvider.Setup(d => d.GetDeploymentByTaskIdAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Deployment { Id = 12, SpaceId = 3 });
        _deploymentDataProvider.Setup(d => d.GetDeploymentByIdAsync(12, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Deployment { Id = 12, SpaceId = 3 });

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _deploymentDataProvider.Verify(d => d.GetDeploymentByTaskIdAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(
            It.Is<DeploymentCompletion>(dc => dc.DeploymentId == 12 && dc.SpaceId == 3 && dc.State == TaskState.Failed),
            It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCancelled_DeploymentMissing_StillCancelsAndCleansCheckpoint()
    {
        var ctx = new DeploymentTaskContext { ServerTaskId = 7 };

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _deploymentDataProvider.Verify(d => d.GetDeploymentByTaskIdAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Cancelling, TaskState.Cancelled, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnCancelled_OperatorAlreadyStartedCancelling_CompletesCancellation()
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });
        _serverTaskService.Setup(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Executing, TaskState.Cancelling, ctx.LeaseOwner, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServerTaskStateTransitionException(TaskState.Cancelling, TaskState.Cancelling));

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Executing, TaskState.Cancelling, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Cancelling, TaskState.Cancelled, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once);
        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(TaskState.Executing, TaskState.Success)]
    [InlineData(TaskState.Executing, TaskState.Failed)]
    [InlineData(TaskState.Executing, TaskState.Cancelled)]
    [InlineData(TaskState.Executing, TaskState.TimedOut)]
    [InlineData(TaskState.Cancelling, TaskState.Success)]
    [InlineData(TaskState.Cancelling, TaskState.Failed)]
    [InlineData(TaskState.Cancelling, TaskState.Cancelled)]
    [InlineData(TaskState.Cancelling, TaskState.TimedOut)]
    public async Task OnCancelled_TaskBecameTerminalDuringTransition_DoesNotRepeatCompletion(string initialState, string terminalState)
    {
        var ctx = CreateContext();
        var targetState = initialState == TaskState.Executing ? TaskState.Cancelling : TaskState.Cancelled;
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = initialState });
        _serverTaskService.Setup(s => s.TransitionStateAsync(ctx.ServerTaskId, initialState, targetState, ctx.LeaseOwner, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServerTaskStateTransitionException(terminalState, targetState));

        await _sut.OnCancelledAsync(ctx, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(TaskState.Executing, TaskState.Pending, TaskState.Cancelling)]
    [InlineData(TaskState.Executing, TaskState.Paused, TaskState.Cancelling)]
    [InlineData(TaskState.Cancelling, TaskState.Executing, TaskState.Cancelled)]
    [InlineData(TaskState.Cancelling, TaskState.Paused, TaskState.Cancelled)]
    [InlineData(TaskState.Executing, TaskState.Cancelled, TaskState.Failed)]
    public async Task OnCancelled_UnexpectedTransitionConflict_Propagates(string initialState, string actualState, string targetState)
    {
        var ctx = CreateContext();
        var exception = new ServerTaskStateTransitionException(actualState, targetState);
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = initialState });
        _serverTaskService.Setup(s => s.TransitionStateAsync(ctx.ServerTaskId, It.IsAny<string>(), It.IsAny<string>(), ctx.LeaseOwner, It.IsAny<CancellationToken>()))
            .ThrowsAsync(exception);

        var thrown = await Should.ThrowAsync<ServerTaskStateTransitionException>(() => _sut.OnCancelledAsync(ctx, CancellationToken.None));

        thrown.ShouldBeSameAs(exception);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ========== OnPausedAsync ==========

    [Fact]
    public async Task OnPaused_AlreadyPaused_DoesNotTransitionState()
    {
        // The common case: manual intervention and guided failure set Paused themselves
        // immediately before throwing DeploymentSuspendedException. Paused → Paused is not a
        // legal edge, so re-writing it here would throw for them.
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Paused });

        await _sut.OnPausedAsync(ctx, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(TaskState.Pending)]
    [InlineData(TaskState.Failed)]
    [InlineData(TaskState.Success)]
    public async Task OnPaused_NotExecuting_LeavesTheStateAlone(string currentState)
    {
        // Executing is the only legal source of a -> Paused edge, and a terminal task
        // has already recorded its outcome. Transitioning blindly would throw. (A Cancelling row is
        // not left alone: the cancel is completed — see AnyPauseOutcome_RacedByACancel_CompletesTheCancel.)
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = currentState });

        await Should.NotThrowAsync(() => _sut.OnPausedAsync(ctx, CancellationToken.None));

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── The guard is shared by all three pause outcomes ──────────────────

    /// <summary>Which pause outcome is being driven; all three share PauseIfStillExecutingAsync.</summary>
    public enum PauseOutcome { Suspended, TimedOut, Transient }

    private Task<DeploymentOutcome> InvokePauseAsync(PauseOutcome outcome, DeploymentTaskContext ctx) => outcome switch
    {
        PauseOutcome.Suspended => _sut.OnPausedAsync(ctx, CancellationToken.None),
        PauseOutcome.TimedOut => _sut.OnTimedOutAsync(ctx, new Exception("timeout"), CancellationToken.None),
        PauseOutcome.Transient => _sut.OnTransientPauseAsync(ctx, new Exception("blip"), CancellationToken.None),
        _ => throw new ArgumentOutOfRangeException(nameof(outcome))
    };

    [Theory]
    [InlineData(PauseOutcome.Suspended)]
    [InlineData(PauseOutcome.TimedOut)]
    [InlineData(PauseOutcome.Transient)]
    public async Task AnyPauseOutcome_RacedByACancel_CompletesTheCancel(PauseOutcome outcome)
    {
        // The row is already Cancelling when the pause reads it: the user's cancel wins, and is completed here rather than skipped. Skipping left the row
        // Cancelling — holding its environment's concurrency slot with agent scripts running — until the stale-task reaper freed it.
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Cancelling });

        (await InvokePauseAsync(outcome, ctx)).ShouldBe(DeploymentOutcome.Cancelled);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Cancelling, TaskState.Cancelled, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), TaskState.Paused, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _checkpointService.Verify(c => c.DeleteAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── A cancel that lands between the read and the write ───────────────

    public enum AnyOutcome { Success, Failure, Suspended, TimedOut, Transient }

    private static Task<DeploymentOutcome> Invoke(DeploymentCompletionHandler sut, AnyOutcome outcome, DeploymentTaskContext ctx) => outcome switch
    {
        AnyOutcome.Success => sut.OnSuccessAsync(ctx, CancellationToken.None),
        AnyOutcome.Failure => sut.OnFailureAsync(ctx, new Exception("boom"), CancellationToken.None),
        AnyOutcome.Suspended => sut.OnPausedAsync(ctx, CancellationToken.None),
        AnyOutcome.TimedOut => sut.OnTimedOutAsync(ctx, new Exception("timeout"), CancellationToken.None),
        _ => sut.OnTransientPauseAsync(ctx, new Exception("blip"), CancellationToken.None)
    };

    private static string TargetOf(AnyOutcome outcome) => outcome switch
    {
        AnyOutcome.Success => TaskState.Success,
        AnyOutcome.Failure => TaskState.Failed,
        _ => TaskState.Paused
    };

    // The row reads Executing, then the user's cancel lands: the conditional write matches no row and the data provider reports the row's real state.
    private void CancelLandsBeforeTheWrite(string target)
    {
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Executing });
        _serverTaskService.Setup(s => s.TransitionStateAsync(1, TaskState.Executing, target, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServerTaskStateTransitionException(TaskState.Cancelling, target));
    }

    [Theory]
    [InlineData(AnyOutcome.Success)]
    [InlineData(AnyOutcome.Failure)]
    [InlineData(AnyOutcome.Suspended)]
    [InlineData(AnyOutcome.TimedOut)]
    [InlineData(AnyOutcome.Transient)]
    public async Task AnyOutcome_WriteRefusedBecauseTheRowIsNowCancelling_CompletesTheCancel_ScriptsFirst(AnyOutcome outcome)
    {
        var order = new List<string>();
        var canceller = new Mock<IInFlightScriptCanceller>();
        canceller.Setup(c => c.CancelAllAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("cancel-scripts")).Returns(Task.CompletedTask);
        CancelLandsBeforeTheWrite(TargetOf(outcome));
        _serverTaskService.Setup(s => s.TransitionStateAsync(1, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("Cancelling->Cancelled")).Returns(Task.CompletedTask);
        var sut = new DeploymentCompletionHandler(_genericDataProvider.Object, _serverTaskService.Object, _deploymentDataProvider.Object, _completionDataProvider.Object, _autoDeployService.Object, _checkpointService.Object, canceller.Object);

        (await Invoke(sut, outcome, CreateContext())).ShouldBe(DeploymentOutcome.Cancelled);

        order.ShouldBe(["cancel-scripts", "Cancelling->Cancelled"]);
        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Once, "exactly one completion record: the cancel's");
        _autoDeployService.Verify(a => a.TriggerAutoDeploymentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Only a refusal because of a user's cancel is answered: a write refused for any other reason still surfaces, exactly as before.
    [Theory]
    [InlineData(AnyOutcome.Success)]
    [InlineData(AnyOutcome.Failure)]
    [InlineData(AnyOutcome.TimedOut)]
    public async Task AnyOutcome_WriteRefusedForAnotherReason_StillThrows(AnyOutcome outcome)
    {
        var target = TargetOf(outcome);
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Executing });
        _serverTaskService.Setup(s => s.TransitionStateAsync(1, TaskState.Executing, target, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ServerTaskStateTransitionException(TaskState.Cancelled, target));

        await Should.ThrowAsync<ServerTaskStateTransitionException>(() => Invoke(_sut, outcome, CreateContext()));

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), TaskState.Cancelling, TaskState.Cancelled, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── The outcome each callback reports is the one it left the task in ──

    [Theory]
    [InlineData(AnyOutcome.Success, DeploymentOutcome.Succeeded)]
    [InlineData(AnyOutcome.Failure, DeploymentOutcome.Failed)]
    [InlineData(AnyOutcome.Suspended, DeploymentOutcome.Paused)]
    [InlineData(AnyOutcome.TimedOut, DeploymentOutcome.Paused)]
    [InlineData(AnyOutcome.Transient, DeploymentOutcome.Paused)]
    public async Task AnyOutcome_WrittenAsIntended_ReportsIt(AnyOutcome outcome, DeploymentOutcome expected)
    {
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Executing });

        (await Invoke(_sut, outcome, CreateContext())).ShouldBe(expected);
    }

    [Fact]
    public async Task OnCancelled_WrittenAsIntended_ReportsCancelled()
        => (await _sut.OnCancelledAsync(CreateContext(), CancellationToken.None)).ShouldBe(DeploymentOutcome.Cancelled);

    [Theory]
    [InlineData(AnyOutcome.Success)]
    [InlineData(AnyOutcome.Failure)]
    [InlineData(AnyOutcome.TimedOut)]
    public async Task AnyOutcome_WhenAnotherRunHoldsTheLease_ReportsNotRecorded(AnyOutcome outcome)
    {
        TaskIsNowLeasedToAnotherRun(TaskState.Executing);

        (await Invoke(_sut, outcome, CreateContext())).ShouldBe(DeploymentOutcome.NotRecorded);
    }

    [Fact]
    public async Task OnCancelled_WhenAnotherRunHoldsTheLease_ReportsNotRecorded()
    {
        TaskIsNowLeasedToAnotherRun(TaskState.Cancelling);

        (await _sut.OnCancelledAsync(CreateContext(), CancellationToken.None)).ShouldBe(DeploymentOutcome.NotRecorded);
    }

    // A suspend site that paused the task itself leaves it Paused: it is paused all the same. A task someone else already resolved is not this run's to announce.
    [Theory]
    [InlineData(TaskState.Paused, DeploymentOutcome.Paused)]
    [InlineData(TaskState.Success, DeploymentOutcome.NotRecorded)]
    [InlineData(TaskState.Cancelled, DeploymentOutcome.NotRecorded)]
    [InlineData(TaskState.Pending, DeploymentOutcome.NotRecorded)]
    public async Task ASkippedPause_ReportsTheStateTheTaskIsIn(string currentState, DeploymentOutcome expected)
    {
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = currentState });

        (await _sut.OnPausedAsync(CreateContext(), CancellationToken.None)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(PauseOutcome.Suspended, TaskState.Paused)]
    [InlineData(PauseOutcome.Suspended, TaskState.Pending)]
    [InlineData(PauseOutcome.Suspended, TaskState.Success)]
    [InlineData(PauseOutcome.TimedOut, TaskState.Paused)]
    [InlineData(PauseOutcome.TimedOut, TaskState.Pending)]
    [InlineData(PauseOutcome.TimedOut, TaskState.Success)]
    [InlineData(PauseOutcome.Transient, TaskState.Paused)]
    [InlineData(PauseOutcome.Transient, TaskState.Pending)]
    [InlineData(PauseOutcome.Transient, TaskState.Success)]
    public async Task AnyPauseOutcome_NotExecuting_LeavesTheStateAlone(PauseOutcome outcome, string currentState)
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = currentState });

        await Should.NotThrowAsync(() => InvokePauseAsync(outcome, ctx));

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(PauseOutcome.Suspended)]
    [InlineData(PauseOutcome.TimedOut)]
    [InlineData(PauseOutcome.Transient)]
    public async Task AnyPauseOutcome_StillExecuting_TransitionsToPaused(PauseOutcome outcome)
    {
        // The positive half: guarding must not stop the pause happening on the normal path.
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await InvokePauseAsync(outcome, ctx);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Executing, TaskState.Paused, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnPaused_StillExecuting_TransitionsToPaused()
    {
        // A suspend site that runs BEFORE the task is claimed as Executing (the checkpoint
        // resume phase) has no from-state of its own to transition, so the outcome must be
        // written here. Leaving such a task Executing is worse than any pause: resume rejects a
        // non-Paused task, cancel only reaches Cancelling, and the row keeps occupying the
        // environment's concurrency slot — blocking every other deployment to that environment.
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnPausedAsync(ctx, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Executing, TaskState.Paused, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnPaused_HostShutdown_WhileExecuting_PersistsRedelivery()
    {
        var ctx = new DeploymentTaskContext { ServerTaskId = 1, ResumeOnRedelivery = true };
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        (await _sut.OnPausedAsync(ctx, CancellationToken.None)).ShouldBe(DeploymentOutcome.Paused);

        _serverTaskService.Verify(s => s.PauseForRedeliveryAsync(ctx.ServerTaskId, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnPaused_HostShutdown_WhileCancelling_CompletesTheCancel()
    {
        var ctx = new DeploymentTaskContext { ServerTaskId = 1, ResumeOnRedelivery = true };
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Cancelling });

        (await _sut.OnPausedAsync(ctx, CancellationToken.None)).ShouldBe(DeploymentOutcome.Cancelled);

        _serverTaskService.Verify(s => s.PauseForRedeliveryAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Cancelling, TaskState.Cancelled, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnPaused_DoesNotCleanupCheckpoint()
    {
        var ctx = CreateContext();

        await _sut.OnPausedAsync(ctx, CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnPaused_DoesNotRecordCompletion()
    {
        var ctx = CreateContext();

        await _sut.OnPausedAsync(ctx, CancellationToken.None);

        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ========== OnTimedOutAsync ==========
    // Timeout is treated as a resumable pause: transition to Paused, KEEP the
    // checkpoint (it's the resume point), and write NO completion record (the
    // deployment hasn't completed — it's suspended).

    [Fact]
    public async Task OnTimedOut_TransitionsExecutingToPaused()
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnTimedOutAsync(ctx, new Exception("timed out"), CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(ctx.ServerTaskId, TaskState.Executing, TaskState.Paused, ctx.LeaseOwner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OnTimedOut_DoesNotCleanupCheckpoint()
    {
        // The headline behaviour: the checkpoint is the resume point. Deleting it
        // (as OnFailure does) would make the timed-out deployment unrecoverable —
        // exactly the regression this feature fixes.
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnTimedOutAsync(ctx, new Exception("timed out"), CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnTimedOut_DoesNotRecordCompletion()
    {
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnTimedOutAsync(ctx, new Exception("timed out"), CancellationToken.None);

        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnTimedOut_DoesNotTriggerAutoDeployments()
    {
        // Auto-deploy chaining only happens on a genuine success. A paused/timed-out
        // deployment hasn't produced a result, so nothing downstream should fire.
        var ctx = CreateContext();
        _serverTaskService.Setup(s => s.GetTaskAsync(ctx.ServerTaskId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskSummaryDto { Id = ctx.ServerTaskId, State = TaskState.Executing });

        await _sut.OnTimedOutAsync(ctx, new Exception("timed out"), CancellationToken.None);

        _autoDeployService.Verify(a => a.TriggerAutoDeploymentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ========== Helpers ==========

    // ========== A run that lost the task's lease ==========

    private void TaskIsNowLeasedToAnotherRun(string state)
    {
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = state });
        _serverTaskService.Setup(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Squid.Core.Services.Deployments.ServerTask.Exceptions.ServerTaskLeaseNotHeldException(1, "this-run", "the-new-run"));
    }

    // The state write is the one thing that tells a run it lost the task; everything after it (the checkpoint the new run resumes from, the auto
    // deployments a finished task triggers) belongs to whoever owns the task now.
    [Fact]
    public async Task OnSuccess_WhenAnotherRunHoldsTheLease_RecordsNothingMore()
    {
        TaskIsNowLeasedToAnotherRun(TaskState.Executing);

        await _sut.OnSuccessAsync(CreateContext(), CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _autoDeployService.Verify(a => a.TriggerAutoDeploymentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnFailure_WhenAnotherRunHoldsTheLease_DoesNotDeleteTheCheckpointTheNewRunResumesFrom()
    {
        TaskIsNowLeasedToAnotherRun(TaskState.Executing);

        await _sut.OnFailureAsync(CreateContext(), new Exception("boom"), CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnCancelled_WhenAnotherRunHoldsTheLease_DoesNotDeleteTheCheckpoint()
    {
        TaskIsNowLeasedToAnotherRun(TaskState.Cancelling);

        await _sut.OnCancelledAsync(CreateContext(), CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(PauseOutcome.Suspended)]
    [InlineData(PauseOutcome.TimedOut)]
    [InlineData(PauseOutcome.Transient)]
    public async Task AnyPauseOutcome_WhenAnotherRunNowOwnsTheExecutingTask_IsRefusedQuietly(PauseOutcome outcome)
    {
        // The run that paused the task earlier is still unwinding when the resume claims it; its late pause must not pause the new run's task.
        TaskIsNowLeasedToAnotherRun(TaskState.Executing);

        await Should.NotThrowAsync(() => InvokePauseAsync(outcome, CreateContext()));

        _serverTaskService.Verify(s => s.TransitionStateAsync(1, TaskState.Executing, TaskState.Paused, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once, "the pause is attempted under this run's lease only");
    }

    // A run whose lease was taken over (silently, e.g. after a VM freeze) learns it only from the owned state write: the completion record is a side
    // effect of the outcome and belongs to the new owner, so it must come after that write succeeded. (Cancelling the scripts of a Cancelling task is
    // not: whichever run owns the task cancels the same scripts, so the cancel path does it first — see OnCancelled_CancelsTheInFlightAgentScripts_….)
    [Theory]
    [InlineData(CompletionOutcome.Success)]
    [InlineData(CompletionOutcome.Failure)]
    [InlineData(CompletionOutcome.Cancelled)]
    public async Task WhenAnotherRunHoldsTheLease_NoCompletionRecordIsWritten(CompletionOutcome outcome)
    {
        TaskIsNowLeasedToAnotherRun(TaskState.Executing);
        var canceller = new Mock<IInFlightScriptCanceller>();
        var sut = new DeploymentCompletionHandler(_genericDataProvider.Object, _serverTaskService.Object, _deploymentDataProvider.Object, _completionDataProvider.Object, _autoDeployService.Object, _checkpointService.Object, canceller.Object);

        await Drive(sut, outcome, CreateContext());

        _completionDataProvider.Verify(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(CompletionOutcome.Success)]
    [InlineData(CompletionOutcome.Failure)]
    [InlineData(CompletionOutcome.Cancelled)]
    public async Task WhenTheRunStillOwnsTheLease_TheCompletionRecordIsWrittenAfterTheStateWrite(CompletionOutcome outcome)
    {
        var order = new List<string>();
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Executing });
        _serverTaskService.Setup(s => s.TransitionStateAsync(1, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("transition")).Returns(Task.CompletedTask);
        _completionDataProvider.Setup(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Callback(() => order.Add("record")).Returns(Task.CompletedTask);

        await Drive(_sut, outcome, CreateContext());

        order.ShouldBe(outcome == CompletionOutcome.Cancelled
            ? new[] { "transition", "transition", "record" }
            : new[] { "transition", "record" });
    }

    // The state write and the record are one transaction: the record is added from INSIDE the transaction closure (not after it) and is saved by the
    // transaction's own SaveChanges (forceSave false), so a failure of either rolls back both.
    [Theory]
    [InlineData(CompletionOutcome.Success)]
    [InlineData(CompletionOutcome.Failure)]
    [InlineData(CompletionOutcome.Cancelled)]
    public async Task TheCompletionRecord_IsAddedInsideTheStateTransaction_WithoutItsOwnSave(CompletionOutcome outcome)
    {
        var inTransaction = false;
        var recordedInside = false;
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Executing });
        _genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<CancellationToken, Task>, CancellationToken>(async (action, ct) => { inTransaction = true; try { await action(ct); } finally { inTransaction = false; } });
        _completionDataProvider.Setup(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), false, It.IsAny<CancellationToken>())).Callback(() => recordedInside = inTransaction).Returns(Task.CompletedTask);

        await Drive(_sut, outcome, CreateContext());

        recordedInside.ShouldBeTrue("the completion record must join the terminal state's transaction");
    }

    // A failed record insert must propagate (no swallow: the task is not terminal, so the runner's failure path still has a legal transition) and must
    // detach the rolled-back entity so later saves on the same scoped context do not replay it.
    [Theory]
    [InlineData(CompletionOutcome.Success)]
    [InlineData(CompletionOutcome.Failure)]
    [InlineData(CompletionOutcome.Cancelled)]
    public async Task WhenTheRecordInsertFails_TheExceptionPropagates_TheEntityIsDetached_AndNothingRunsAfter(CompletionOutcome outcome)
    {
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Executing });
        _completionDataProvider.Setup(c => c.AddDeploymentCompletionAsync(It.IsAny<DeploymentCompletion>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db blip"));

        await Should.ThrowAsync<InvalidOperationException>(() => Drive(_sut, outcome, CreateContext()));

        _completionDataProvider.Verify(c => c.Detach(It.IsAny<DeploymentCompletion>()), Times.Never, "nothing was handed to the tracker when the add itself threw");
        _checkpointService.Verify(c => c.DeleteAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _autoDeployService.Verify(a => a.TriggerAutoDeploymentsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(CompletionOutcome.Success)]
    [InlineData(CompletionOutcome.Failure)]
    [InlineData(CompletionOutcome.Cancelled)]
    public async Task WhenTheTransactionFailsAfterTheRecordWasAdded_TheTrackedEntityIsDetached(CompletionOutcome outcome)
    {
        _serverTaskService.Setup(s => s.GetTaskAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskSummaryDto { Id = 1, State = TaskState.Executing });
        _genericDataProvider.Setup(g => g.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns<Func<CancellationToken, Task>, CancellationToken>(async (action, ct) => { await action(ct); throw new InvalidOperationException("commit failed"); });

        await Should.ThrowAsync<InvalidOperationException>(() => Drive(_sut, outcome, CreateContext()));

        _completionDataProvider.Verify(c => c.Detach(It.Is<DeploymentCompletion>(dc => dc.DeploymentId == 1)), Times.Once);
    }

    public enum CompletionOutcome { Success, Failure, Cancelled }

    private static Task Drive(DeploymentCompletionHandler sut, CompletionOutcome outcome, DeploymentTaskContext ctx) => outcome switch
    {
        CompletionOutcome.Success => sut.OnSuccessAsync(ctx, CancellationToken.None),
        CompletionOutcome.Failure => sut.OnFailureAsync(ctx, new Exception("boom"), CancellationToken.None),
        _ => sut.OnCancelledAsync(ctx, CancellationToken.None)
    };

    private static DeploymentTaskContext CreateContext()
    {
        return new DeploymentTaskContext
        {
            ServerTaskId = 1,
            Deployment = new Deployment { Id = 1, SpaceId = 1 }
        };
    }
}
