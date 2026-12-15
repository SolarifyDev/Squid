using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using System;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Settings.ServerTask;
using Squid.Message.Enums;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

public class ServerTaskControlServiceCancelTests
{
    private readonly Mock<IServerTaskDataProvider> _dataProvider = new();
    private readonly Mock<IServerTaskService> _serverTaskService = new();
    private readonly Mock<ITaskCancellationRegistry> _registry = new();
    private readonly Mock<IDeploymentInterruptionService> _interruptionService = new();
    private readonly Mock<IDeploymentCheckpointService> _checkpointService = new();
    private readonly Mock<ISquidBackgroundJobClient> _jobClient = new();
    private readonly Mock<IInFlightScriptCanceller> _scriptCanceller = new();
    private readonly ServerTaskControlService _sut;

    public ServerTaskControlServiceCancelTests()
    {
        _sut = new ServerTaskControlService(_dataProvider.Object, _serverTaskService.Object, _registry.Object, _interruptionService.Object, _checkpointService.Object, _jobClient.Object, _scriptCanceller.Object);
    }

    // A pause keeps the agent script running; the checkpoint holds its only ticket. Cancelling the paused task must stop the script BEFORE that
    // checkpoint is deleted — afterwards nothing can say what to cancel.
    [Fact]
    public async Task CancelPaused_CancelsTheInFlightAgentScripts_BeforeDeletingTheCheckpoint()
    {
        var order = new List<string>();
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskEntity { Id = 1, State = TaskState.Paused });
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("cancel-scripts")).ReturnsAsync(true);
        _checkpointService.Setup(c => c.DeleteAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("delete-checkpoint")).Returns(Task.CompletedTask);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        order.ShouldBe(["cancel-scripts", "delete-checkpoint"]);
    }

    // A running task's own pipeline cancels its script through the observer; a second cancel from the control service would race it.
    [Fact]
    public async Task CancelExecuting_LeavesTheAgentScriptToTheRunningPipeline()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskEntity { Id = 1, State = TaskState.Executing });

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _scriptCanceller.Verify(c => c.CancelAllAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ForceCancelStuck_CancelsTheInFlightAgentScripts_BeforeDeletingTheCheckpoint()
    {
        var order = new List<string>();
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskEntity { Id = 1, State = TaskState.Cancelling, LastModifiedDate = DateTimeOffset.UtcNow.AddMinutes(-5) });
        _scriptCanceller.Setup(c => c.CancelAllAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("cancel-scripts")).Returns(Task.CompletedTask);
        _checkpointService.Setup(c => c.DeleteAsync(1, It.IsAny<CancellationToken>())).Callback(() => order.Add("delete-checkpoint")).Returns(Task.CompletedTask);

        await _sut.ForceCancelStuckTaskAsync(1, CancellationToken.None);

        order.ShouldBe(["cancel-scripts", "delete-checkpoint"]);
    }

    [Fact]
    public async Task CancelPaused_WithoutACanceller_StillCancelsAndDeletesTheCheckpoint()
    {
        var sut = new ServerTaskControlService(_dataProvider.Object, _serverTaskService.Object, _registry.Object, _interruptionService.Object, _checkpointService.Object, _jobClient.Object);
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskEntity { Id = 1, State = TaskState.Paused });

        await sut.CancelTaskAsync(1, CancellationToken.None);

        _checkpointService.Verify(c => c.DeleteAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancelExecuting_TransitionsToCancelling()
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Executing };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(1, TaskState.Executing, TaskState.Cancelling, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancelExecuting_SignalsCancellationRegistry()
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Executing };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _registry.Verify(r => r.TryCancel(1), Times.Once);
    }

    [Fact]
    public async Task CancelExecuting_WithJobId_DeletesHangfireJob()
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Executing, JobId = "hangfire-job-1" };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _jobClient.Verify(j => j.DeleteJob("hangfire-job-1"), Times.Once);
    }

    [Fact]
    public async Task CancelExecuting_WithoutJobId_DoesNotDeleteJob()
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Executing, JobId = null };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _jobClient.Verify(j => j.DeleteJob(It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelPaused_OnlyFinishesAfterTheAgentConfirms(bool confirmed)
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Paused };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(confirmed);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(1, TaskState.Paused, TaskState.Cancelling, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(s => s.TransitionStateAsync(1, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<string>(), It.IsAny<CancellationToken>()), confirmed ? Times.Once() : Times.Never());
        _checkpointService.Verify(c => c.DeleteAsync(1, It.IsAny<CancellationToken>()), confirmed ? Times.Once() : Times.Never());
        _interruptionService.Verify(i => i.CancelPendingInterruptionsAsync(1, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancelPaused_WhenCancelFails_DisposesLeaseThenReleasesStaleClaimForImmediateReaperRetry()
    {
        var order = new List<string>();
        string claimedOwner = null;
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Paused };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);
        _serverTaskService.Setup(s => s.TransitionStateAsync(1, TaskState.Paused, TaskState.Cancelling, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, string, string, CancellationToken>((_, _, _, owner, _) => claimedOwner = owner)
            .Returns(Task.CompletedTask);
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(1, It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("cancel-scripts"))
            .ReturnsAsync(false);

        var lease = new Mock<IServerTaskLease>();
        lease.SetupGet(l => l.IsLost).Returns(false);
        lease.SetupGet(l => l.LostToken).Returns(CancellationToken.None);
        lease.Setup(l => l.DisposeAsync())
            .Callback(() => order.Add("dispose-lease"))
            .Returns(ValueTask.CompletedTask);
        var leaseKeeper = new Mock<IServerTaskLeaseKeeper>();
        leaseKeeper.Setup(k => k.Start(1, It.IsAny<string>())).Returns(lease.Object);

        var leaseDataProvider = new Mock<IServerTaskLeaseDataProvider>();
        leaseDataProvider.Setup(l => l.ReleaseStaleClaimAsync(1, It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, TimeSpan, CancellationToken>((_, owner, _, _) => order.Add($"release:{owner}"))
            .ReturnsAsync(1);

        var sut = new ServerTaskControlService(
            _dataProvider.Object, _serverTaskService.Object, _registry.Object,
            _interruptionService.Object, _checkpointService.Object, _jobClient.Object,
            _scriptCanceller.Object, leaseKeeper: leaseKeeper.Object, leaseDataProvider: leaseDataProvider.Object,
            serverTaskSetting: new ServerTaskSetting());

        await sut.CancelTaskAsync(1, CancellationToken.None);

        claimedOwner.ShouldNotBeNullOrWhiteSpace();
        order.ShouldBe(["cancel-scripts", "dispose-lease", $"release:{claimedOwner}"]);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CancelPaused_WhenSucceededOrLeaseLost_DoesNotReleaseStaleClaim(bool confirmed, bool leaseLost)
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Paused };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);
        _scriptCanceller.Setup(c => c.TryCancelAllAndClearAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(confirmed);

        var lease = new Mock<IServerTaskLease>();
        lease.SetupGet(l => l.IsLost).Returns(leaseLost);
        lease.SetupGet(l => l.LostToken).Returns(CancellationToken.None);
        var leaseKeeper = new Mock<IServerTaskLeaseKeeper>();
        leaseKeeper.Setup(k => k.Start(1, It.IsAny<string>())).Returns(lease.Object);
        var leaseDataProvider = new Mock<IServerTaskLeaseDataProvider>();

        var sut = new ServerTaskControlService(
            _dataProvider.Object, _serverTaskService.Object, _registry.Object,
            _interruptionService.Object, _checkpointService.Object, _jobClient.Object,
            _scriptCanceller.Object, leaseKeeper: leaseKeeper.Object, leaseDataProvider: leaseDataProvider.Object,
            serverTaskSetting: new ServerTaskSetting());

        await sut.CancelTaskAsync(1, CancellationToken.None);

        leaseDataProvider.Verify(l => l.ReleaseStaleClaimAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CancelPending_TransitionsDirectlyToCancelled()
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Pending, JobId = "job-1" };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(1, TaskState.Pending, TaskState.Cancelled, It.IsAny<CancellationToken>()), Times.Once);
        _jobClient.Verify(j => j.DeleteJob("job-1"), Times.Once);
    }

    [Fact]
    public async Task CancelAlreadyCancelling_IsIdempotent()
    {
        var task = new ServerTaskEntity { Id = 1, State = TaskState.Cancelling };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);

        await _sut.CancelTaskAsync(1, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // An imported Octopus task keeps its original state (R8) but is read-only history: cancelling it — whatever that
    // state is — must be refused before anything is touched (no transition, no registry signal, no job deletion).
    [Theory]
    [InlineData(TaskState.Executing)]
    [InlineData(TaskState.Pending)]
    [InlineData(TaskState.Paused)]
    [InlineData(TaskState.Cancelling)]
    public async Task ImportedTask_Throws409Exception(string state)
    {
        var task = new ServerTaskEntity { Id = 1, State = state, JobId = "job-1" };
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(task);
        _dataProvider.Setup(d => d.IsImportedAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var ex = await Should.ThrowAsync<ImportedServerTaskReadOnlyException>(() => _sut.CancelTaskAsync(1, CancellationToken.None));

        ex.TaskId.ShouldBe(1);
        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _registry.Verify(r => r.TryCancel(It.IsAny<int>()), Times.Never);
        _jobClient.Verify(j => j.DeleteJob(It.IsAny<string>()), Times.Never);
        _interruptionService.Verify(i => i.CancelPendingInterruptionsAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("Runbook", TaskState.Executing)]
    [InlineData("runbook", TaskState.Success)]
    [InlineData("RUNBOOK", TaskState.Cancelling)]
    public async Task ForceCancelRunbook_ChecksAdminPermissionBeforeState_CaseInsensitive(string serverTaskType, string state)
    {
        var auth = new Mock<IAuthorizationService>();
        auth.Setup(a => a.EnsurePermissionAsync(It.Is<PermissionCheckRequest>(r => r.Permission == Permission.AdministerSystem), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PermissionDeniedException(Permission.AdministerSystem, "denied"));
        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.Id).Returns(7);
        user.SetupGet(u => u.IsInternal).Returns(false);

        var sut = new ServerTaskControlService(
            _dataProvider.Object, _serverTaskService.Object, _registry.Object,
            _interruptionService.Object, _checkpointService.Object, _jobClient.Object,
            _scriptCanceller.Object, auth.Object, user.Object);

        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskEntity { Id = 10, ServerTaskType = serverTaskType, State = state, LastModifiedDate = DateTimeOffset.UtcNow.AddMinutes(-5) });

        await Should.ThrowAsync<PermissionDeniedException>(() => sut.ForceCancelStuckTaskAsync(10, CancellationToken.None));

        _serverTaskService.Verify(s => s.TransitionStateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ForceCancelRunbook_CancelsRegistryAndDeletesJob()
    {
        var auth = new Mock<IAuthorizationService>();
        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.Id).Returns(1);
        user.SetupGet(u => u.IsInternal).Returns(false);
        var logWriter = new Mock<IDeploymentLogWriter>();

        var sut = new ServerTaskControlService(
            _dataProvider.Object, _serverTaskService.Object, _registry.Object,
            _interruptionService.Object, _checkpointService.Object, _jobClient.Object,
            _scriptCanceller.Object, auth.Object, user.Object, logWriter.Object);

        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(11, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskEntity
            {
                Id = 11,
                ServerTaskType = "runbook",
                State = TaskState.Cancelling,
                JobId = "rb-job-11",
                LastModifiedDate = DateTimeOffset.UtcNow.AddMinutes(-5)
            });

        await sut.ForceCancelStuckTaskAsync(11, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(11, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<CancellationToken>()), Times.Once);
        _registry.Verify(r => r.TryCancel(11), Times.Once);
        _jobClient.Verify(j => j.DeleteJob("rb-job-11"), Times.Once);
        _checkpointService.Verify(c => c.DeleteAsync(11, CancellationToken.None), Times.Once);
        logWriter.Verify(w => w.TryCloseRunningNodesAsync(11), Times.Once);
    }

    [Fact]
    public async Task ForceCancelRunbook_LegacyUnleasedExecutingPastGrace_TransitionsAndCleansUp()
    {
        var auth = new Mock<IAuthorizationService>();
        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.Id).Returns(1);
        user.SetupGet(u => u.IsInternal).Returns(false);

        var sut = new ServerTaskControlService(
            _dataProvider.Object, _serverTaskService.Object, _registry.Object,
            _interruptionService.Object, _checkpointService.Object, _jobClient.Object,
            _scriptCanceller.Object, auth.Object, user.Object);

        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(12, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ServerTaskEntity
            {
                Id = 12,
                ServerTaskType = RunbookTaskTypes.Runbook,
                State = TaskState.Executing,
                LeaseOwner = null,
                JobId = "legacy-job-12",
                LastModifiedDate = DateTimeOffset.UtcNow.AddMinutes(-5)
            });

        await sut.ForceCancelStuckTaskAsync(12, CancellationToken.None);

        _serverTaskService.Verify(s => s.TransitionStateAsync(12, TaskState.Executing, TaskState.Cancelling, It.IsAny<CancellationToken>()), Times.Once);
        _serverTaskService.Verify(s => s.TransitionStateAsync(12, TaskState.Cancelling, TaskState.Cancelled, It.IsAny<CancellationToken>()), Times.Once);
        _registry.Verify(r => r.TryCancel(12), Times.Once);
        _jobClient.Verify(j => j.DeleteJob("legacy-job-12"), Times.Once);
    }
}
