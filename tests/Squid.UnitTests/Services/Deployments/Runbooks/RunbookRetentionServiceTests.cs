using System.Linq;
using System.Linq.Expressions;
using Mediator.Net.Context;
using Squid.Core.Handlers.CommandHandlers.Deployments.LifeCycle;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Models.Deployments.Runbook;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookRetentionServiceTests
{
    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, null)]
    [InlineData(RunbookRunRetentionMode.Forever, null)]
    [InlineData(RunbookRunRetentionMode.Runs, 1)]
    [InlineData(RunbookRunRetentionMode.Runs, 100)]
    [InlineData(RunbookRunRetentionMode.Days, 1)]
    [InlineData(RunbookRunRetentionMode.Days, 30)]
    public void EnsureValid_ValidPolicy_DoesNotThrow(RunbookRunRetentionMode mode, int? quantity)
    {
        var policy = new RunbookRunRetentionPolicy(mode, quantity);

        Should.NotThrow(() => RunbookRetentionService.EnsureValid(policy, "RunRetentionPolicy"));
    }

    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, 0)]
    [InlineData(RunbookRunRetentionMode.Default, 1)]
    [InlineData(RunbookRunRetentionMode.Forever, 0)]
    [InlineData(RunbookRunRetentionMode.Forever, 10)]
    [InlineData(RunbookRunRetentionMode.Runs, null)]
    [InlineData(RunbookRunRetentionMode.Runs, 0)]
    [InlineData(RunbookRunRetentionMode.Runs, -1)]
    [InlineData(RunbookRunRetentionMode.Runs, int.MinValue)]
    [InlineData(RunbookRunRetentionMode.Days, null)]
    [InlineData(RunbookRunRetentionMode.Days, 0)]
    [InlineData(RunbookRunRetentionMode.Days, -7)]
    [InlineData(RunbookRunRetentionMode.Days, int.MinValue)]
    [InlineData((RunbookRunRetentionMode)999, null)]
    [InlineData((RunbookRunRetentionMode)999, 5)]
    [InlineData((RunbookRunRetentionMode)(-1), 5)]
    public void EnsureValid_InvalidPolicy_ThrowsRunbookValidationException(RunbookRunRetentionMode mode, int? quantity)
    {
        var policy = new RunbookRunRetentionPolicy(mode, quantity);

        var ex = Should.Throw<RunbookValidationException>(
            () => RunbookRetentionService.EnsureValid(policy, "RunRetentionPolicy"));

        ex.Code.ShouldBe("runbook.invalid_retention_policy");
        ex.Field.ShouldBe("RunRetentionPolicy");
    }

    [Fact]
    public async Task EnforceRetentionPolicyCommandHandler_DelegatesToProjectAndRunbookRetention()
    {
        var callOrder = new List<string>();
        var projectEnforcer = new Mock<IRetentionPolicyEnforcer>();
        var runbookRetention = new Mock<IRunbookRetentionService>();
        using var cts = new CancellationTokenSource();

        projectEnforcer
            .Setup(e => e.EnforceRetentionForAllProjectsAsync(cts.Token))
            .Callback(() => callOrder.Add("projects"))
            .ReturnsAsync(4);

        runbookRetention
            .Setup(r => r.EnforceAsync(cts.Token))
            .Callback(() => callOrder.Add("runbooks"))
            .Returns(Task.CompletedTask);

        var context = new Mock<IReceiveContext<EnforceRetentionPolicyCommand>>();
        context.SetupGet(c => c.Message).Returns(new EnforceRetentionPolicyCommand());

        var handler = new EnforceRetentionPolicyCommandHandler(projectEnforcer.Object, runbookRetention.Object);
        var response = await handler.Handle(context.Object, cts.Token);

        response.Data.ProjectCount.ShouldBe(4);
        callOrder.ShouldBe(["projects", "runbooks"]);
        projectEnforcer.Verify(e => e.EnforceRetentionForAllProjectsAsync(cts.Token), Times.Once);
        runbookRetention.Verify(r => r.EnforceAsync(cts.Token), Times.Once);
    }

    [Theory]
    [InlineData(RunbookRunRetentionMode.Default, null)]
    [InlineData(RunbookRunRetentionMode.Runs, 5)]
    public async Task EnforceAsync_LocksSpaceForShareBeforeLockingRunbookForUpdate(RunbookRunRetentionMode mode, int? quantity)
    {
        var callOrder = new List<string>();
        var runbook = new Runbook
        {
            Id = 42,
            ProjectId = 10,
            SpaceId = 7,
            Name = "Cleanup",
            RunRetentionPolicy = new RunbookRunRetentionPolicy(mode, quantity)
        };
        var space = new Space
        {
            Id = 7,
            Name = "Team Space",
            DefaultRunbookRunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Runs, 3)
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());

        var transactions = new Mock<IGenericDataProvider>();
        transactions.Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task> action, CancellationToken ct) => action(ct));

        var history = new Mock<IRunbookHistoryDataProvider>();
        history.SetupSequence(h => h.GetRunbookIdsBatchAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RunbookRetentionTarget(runbook.Id, runbook.SpaceId)])
            .ReturnsAsync([]);
        history.Setup(h => h.ReadSpaceForRetentionAsync(runbook.SpaceId, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("lock_space"))
            .ReturnsAsync(space);
        history.Setup(h => h.LockRunbookAsync(runbook.Id, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("lock_runbook"))
            .ReturnsAsync(true);
        history.Setup(h => h.GetExpiredTaskIdsAsync(runbook, It.IsAny<int>(), It.IsAny<DateTimeOffset>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("get_expired"))
            .ReturnsAsync([101]);
        history.Setup(h => h.DeleteRunsAsync(runbook.Id, It.IsAny<List<int>>(), It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("delete_runs"))
            .Returns(Task.CompletedTask);
        history.Setup(h => h.DeleteUnreferencedSnapshotsAsync(runbook, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("delete_snapshots"))
            .Returns(Task.CompletedTask);

        var sut = new RunbookRetentionService(repository.Object, transactions.Object, history.Object);

        await sut.EnforceAsync(CancellationToken.None);

        callOrder.ShouldBe(["lock_space", "lock_runbook", "get_expired", "delete_runs", "delete_snapshots"]);
    }

    [Fact]
    public async Task EnforceAsync_WhenSpaceDeletedBeforeLock_ReturnsEarlyWithoutLockingRunbook()
    {
        var repository = new Mock<IRepository>();
        var transactions = new Mock<IGenericDataProvider>();
        transactions.Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task> action, CancellationToken ct) => action(ct));

        var history = new Mock<IRunbookHistoryDataProvider>();
        history.SetupSequence(h => h.GetRunbookIdsBatchAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RunbookRetentionTarget(42, 7)])
            .ReturnsAsync([]);
        history.Setup(h => h.ReadSpaceForRetentionAsync(7, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Space)null);

        var sut = new RunbookRetentionService(repository.Object, transactions.Object, history.Object);

        await sut.EnforceAsync(CancellationToken.None);

        history.Verify(h => h.ReadSpaceForRetentionAsync(7, It.IsAny<CancellationToken>()), Times.Once);
        history.Verify(h => h.LockRunbookAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        history.Verify(h => h.DeleteRunsAsync(It.IsAny<int>(), It.IsAny<List<int>>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnforceAsync_WhenDefaultSpaceRowMissing_FallsBackToServerDefaultAndEnforcesRetention()
    {
        var runbook = new Runbook
        {
            Id = 43,
            ProjectId = 10,
            SpaceId = 1,
            Name = "Default Space Cleanup",
            RunRetentionPolicy = new RunbookRunRetentionPolicy(RunbookRunRetentionMode.Default)
        };

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.QueryNoTracking<Runbook>(It.IsAny<Expression<Func<Runbook, bool>>>()))
            .Returns(new[] { runbook }.AsQueryable().BuildMock());

        var transactions = new Mock<IGenericDataProvider>();
        transactions.Setup(t => t.ExecuteInTransactionAsync(It.IsAny<Func<CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns((Func<CancellationToken, Task> action, CancellationToken ct) => action(ct));

        var history = new Mock<IRunbookHistoryDataProvider>();
        history.SetupSequence(h => h.GetRunbookIdsBatchAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RunbookRetentionTarget(runbook.Id, runbook.SpaceId)])
            .ReturnsAsync([]);
        history.Setup(h => h.ReadSpaceForRetentionAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Space)null);
        history.Setup(h => h.LockRunbookAsync(runbook.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        history.Setup(h => h.GetExpiredTaskIdsAsync(runbook, 100, DateTimeOffset.MaxValue, It.IsAny<CancellationToken>()))
            .ReturnsAsync([201]);
        history.Setup(h => h.DeleteRunsAsync(runbook.Id, It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 201 })), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        history.Setup(h => h.DeleteUnreferencedSnapshotsAsync(runbook, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var sut = new RunbookRetentionService(repository.Object, transactions.Object, history.Object);

        await sut.EnforceAsync(CancellationToken.None);

        history.Verify(h => h.ReadSpaceForRetentionAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        history.Verify(h => h.LockRunbookAsync(runbook.Id, It.IsAny<CancellationToken>()), Times.Once);
        history.Verify(h => h.GetExpiredTaskIdsAsync(runbook, 100, DateTimeOffset.MaxValue, It.IsAny<CancellationToken>()), Times.Once);
        history.Verify(h => h.DeleteRunsAsync(runbook.Id, It.Is<List<int>>(ids => ids.SequenceEqual(new[] { 201 })), It.IsAny<CancellationToken>()), Times.Once);
        history.Verify(h => h.DeleteUnreferencedSnapshotsAsync(runbook, It.IsAny<CancellationToken>()), Times.Once);
    }
}
