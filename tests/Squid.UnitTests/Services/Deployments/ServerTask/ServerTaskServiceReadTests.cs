using System.Collections.Generic;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Lease;
using Squid.Core.Settings.ServerTask;
using ActivityLogEntity = Squid.Core.Persistence.Entities.Deployments.ActivityLog;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using ServerTaskLogEntity = Squid.Core.Persistence.Entities.Deployments.ServerTaskLog;

namespace Squid.UnitTests.Services.Deployments.ServerTask;

/// <summary>
/// The task-details read is what the deployment page polls; it carries <c>IsImported</c> so the UI can stop polling and
/// hide task controls for read-only Octopus history.
/// </summary>
public class ServerTaskServiceReadTests
{
    private readonly Mock<IServerTaskDataProvider> _dataProvider = new();
    private readonly Mock<IActivityLogDataProvider> _activityLogs = new();
    private readonly Mock<IServerTaskLogDataProvider> _logs = new();
    private readonly Mock<IServerTaskLeaseDataProvider> _leases = new();
    private readonly ServerTaskService _sut;

    public ServerTaskServiceReadTests()
    {
        _sut = new ServerTaskService(_dataProvider.Object, _activityLogs.Object, _logs.Object,
            _leases.Object, new ServerTaskStepReader(_logs.Object), new ServerTaskSetting(),
            Mock.Of<IRunbookTaskAccessGuard>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetTaskDetails_CarriesTheImportedMarker(bool imported)
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskEntity { Id = 3, State = TaskState.Executing });
        _dataProvider.Setup(d => d.IsImportedAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(imported);
        _activityLogs.Setup(a => a.GetTreeByTaskIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(new List<ActivityLogEntity>());
        _logs.Setup(l => l.GetLatestLogsPerNodeAsync(3, It.IsAny<IReadOnlyCollection<long>>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ServerTaskLogEntity>());
        _logs.Setup(l => l.GetLatestUnscopedLogsByTaskAsync(3, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ServerTaskLogEntity>());

        var details = await _sut.GetTaskDetailsAsync(3);

        details.Task.IsImported.ShouldBe(imported);
    }

    // The page follows the task from this number: a line written while the logs are read must have a higher one, or it is in neither answer.
    [Theory]
    [InlineData(41L, 41L)]
    [InlineData(0L, null)]
    public async Task GetTaskDetails_CarriesTheLastLinesNumber_ReadBeforeTheLogs(long last, long? expected)
    {
        var areLogsRead = false;

        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(new ServerTaskEntity { Id = 3, State = TaskState.Executing });
        _activityLogs.Setup(a => a.GetTreeByTaskIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync([new ActivityLogEntity { Id = 8, ServerTaskId = 3 }]);
        _logs.Setup(l => l.GetLatestLogsPerNodeAsync(3, new long[] { 8 }, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]).Callback(() => areLogsRead = true);
        _logs.Setup(l => l.GetLatestUnscopedLogsByTaskAsync(3, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]).Callback(() => areLogsRead = true);
        _leases.Setup(l => l.GetMaxLogSequenceAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(last).Callback(() => areLogsRead.ShouldBeFalse());

        var details = await _sut.GetTaskDetailsAsync(3);

        details.LastSequenceNumber.ShouldBe(expected);
        areLogsRead.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IsImported_DelegatesToTheDataProvider(bool imported)
    {
        _dataProvider.Setup(d => d.IsImportedAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync(imported);

        (await _sut.IsImportedAsync(9)).ShouldBe(imported);
    }
}
