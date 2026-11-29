using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.ActivityLog;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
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
    private readonly ServerTaskService _sut;

    public ServerTaskServiceReadTests()
    {
        _sut = new ServerTaskService(_dataProvider.Object, _activityLogs.Object, _logs.Object, Mock.Of<Squid.Core.Services.Deployments.ServerTask.Lease.IServerTaskLeaseDataProvider>(), new Squid.Core.Settings.ServerTask.ServerTaskSetting());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetTaskDetails_CarriesTheImportedMarker(bool imported)
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), null)).ReturnsAsync(new ServerTaskEntity { Id = 3, State = TaskState.Executing });
        _dataProvider.Setup(d => d.IsImportedAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(imported);
        _activityLogs.Setup(a => a.GetTreeByTaskIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(new List<ActivityLogEntity>());
        _logs.Setup(l => l.GetLatestUnscopedLogsByTaskAsync(3, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ServerTaskLogEntity>());

        var details = await _sut.GetTaskDetailsAsync(3);

        details.Task.IsImported.ShouldBe(imported);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IsImported_DelegatesToTheDataProvider(bool imported)
    {
        _dataProvider.Setup(d => d.IsImportedAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync(imported);

        (await _sut.IsImportedAsync(9)).ShouldBe(imported);
    }

    [Fact]
    public async Task GetTask_NotFound_ThrowsNotFound()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(404, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync((ServerTaskEntity)null);

        await Should.ThrowAsync<ServerTaskNotFoundException>(() => _sut.GetTaskAsync(404));
    }

    [Fact]
    public async Task GetTaskDetails_NotFound_ThrowsNotFound()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(404, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync((ServerTaskEntity)null);

        await Should.ThrowAsync<ServerTaskNotFoundException>(() => _sut.GetTaskDetailsAsync(404));
    }

    [Fact]
    public async Task GetTaskLogs_NotFound_ThrowsNotFound()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(404, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync((ServerTaskEntity)null);

        await Should.ThrowAsync<ServerTaskNotFoundException>(() => _sut.GetTaskLogsAsync(404));

        _logs.Verify(l => l.GetLogsByTaskIdAfterSequenceAsync(
            It.IsAny<int>(),
            It.IsAny<long?>(),
            It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetTaskNodeLogs_NotFound_ThrowsNotFound()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(404, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync((ServerTaskEntity)null);

        await Should.ThrowAsync<ServerTaskNotFoundException>(() => _sut.GetTaskNodeLogsAsync(404, 9));

        _logs.Verify(l => l.GetLogsByTaskAndNodeAfterSequenceAsync(
            It.IsAny<int>(),
            It.IsAny<long>(),
            It.IsAny<long?>(),
            It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetTask_WithSpace_PassesSpaceToProvider()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5))
            .ReturnsAsync(new ServerTaskEntity { Id = 3, SpaceId = 5, State = TaskState.Executing });

        await _sut.GetTaskAsync(3, CancellationToken.None, 5);

        _dataProvider.Verify(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5), Times.Once);
    }

    [Fact]
    public async Task GetTaskDetails_WithSpace_PassesSpaceToProvider()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5))
            .ReturnsAsync(new ServerTaskEntity { Id = 3, SpaceId = 5, State = TaskState.Executing });
        _dataProvider.Setup(d => d.IsImportedAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _activityLogs.Setup(a => a.GetTreeByTaskIdAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _logs.Setup(l => l.GetLatestUnscopedLogsByTaskAsync(3, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await _sut.GetTaskDetailsAsync(3, ct: CancellationToken.None, spaceId: 5);

        _dataProvider.Verify(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5), Times.Once);
    }

    [Fact]
    public async Task GetTaskLogs_WithSpace_PassesSpaceToVisibilityCheck()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5))
            .ReturnsAsync(new ServerTaskEntity { Id = 3, SpaceId = 5, State = TaskState.Executing });
        _logs.Setup(l => l.GetLogsByTaskIdAfterSequenceAsync(3, null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await _sut.GetTaskLogsAsync(3, ct: CancellationToken.None, spaceId: 5);

        _dataProvider.Verify(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5), Times.Once);
    }

    [Fact]
    public async Task GetTaskNodeLogs_WithSpace_PassesSpaceToVisibilityCheck()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5))
            .ReturnsAsync(new ServerTaskEntity { Id = 3, SpaceId = 5, State = TaskState.Executing });
        _logs.Setup(l => l.GetLogsByTaskAndNodeAfterSequenceAsync(3, 9, null, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await _sut.GetTaskNodeLogsAsync(3, 9, ct: CancellationToken.None, spaceId: 5);

        _dataProvider.Verify(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), 5), Times.Once);
    }

    [Fact]
    public async Task GetTaskList_WithSpace_PassesSpaceToProvider()
    {
        _dataProvider.Setup(d => d.GetServerTasksByProjectAsync(11, null, 0, 30, It.IsAny<CancellationToken>(), 5))
            .ReturnsAsync((1, [new ServerTaskEntity { Id = 3, ProjectId = 11, SpaceId = 5, State = TaskState.Executing }]));

        await _sut.GetTaskListAsync(11, spaceId: 5);

        _dataProvider.Verify(d => d.GetServerTasksByProjectAsync(11, null, 0, 30, It.IsAny<CancellationToken>(), 5), Times.Once);
    }

    [Fact]
    public async Task GetTask_WithoutSpace_AllowsSystemRead()
    {
        _dataProvider.Setup(d => d.GetServerTaskByIdAsync(3, It.IsAny<CancellationToken>(), null))
            .ReturnsAsync(new ServerTaskEntity { Id = 3, State = TaskState.Executing });

        var task = await _sut.GetTaskAsync(3, CancellationToken.None, spaceId: null);

        task.Id.ShouldBe(3);
    }

    [Fact]
    public async Task GetServerTaskByIdAsync_WithSpace_HidesOtherAndNullSpaceTasks()
    {
        await using var db = CreateDbContext();
        var provider = new ServerTaskDataProvider(new EfRepository(db), db);
        AddTasks(db,
            new ServerTaskEntity { Id = 101, ProjectId = 11, SpaceId = 5, State = TaskState.Success },
            new ServerTaskEntity { Id = 102, ProjectId = 11, SpaceId = 6, State = TaskState.Success },
            new ServerTaskEntity { Id = 103, ProjectId = 11, SpaceId = null, State = TaskState.Success });
        await db.SaveChangesAsync();

        (await provider.GetServerTaskByIdAsync(101, CancellationToken.None, 5)).Id.ShouldBe(101);
        (await provider.GetServerTaskByIdAsync(102, CancellationToken.None, 5)).ShouldBeNull();
        (await provider.GetServerTaskByIdAsync(103, CancellationToken.None, 5)).ShouldBeNull();
    }

    [Fact]
    public async Task GetServerTaskByIdNoTrackingAsync_WithSpace_HidesOtherAndNullSpaceTasks()
    {
        await using var db = CreateDbContext();
        var provider = new ServerTaskDataProvider(new EfRepository(db), db);
        AddTasks(db,
            new ServerTaskEntity { Id = 101, ProjectId = 11, SpaceId = 5, State = TaskState.Success },
            new ServerTaskEntity { Id = 102, ProjectId = 11, SpaceId = 6, State = TaskState.Success },
            new ServerTaskEntity { Id = 103, ProjectId = 11, SpaceId = null, State = TaskState.Success });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        (await provider.GetServerTaskByIdNoTrackingAsync(101, CancellationToken.None, 5)).Id.ShouldBe(101);
        (await provider.GetServerTaskByIdNoTrackingAsync(102, CancellationToken.None, 5)).ShouldBeNull();
        (await provider.GetServerTaskByIdNoTrackingAsync(103, CancellationToken.None, 5)).ShouldBeNull();
        db.ChangeTracker.Entries<ServerTaskEntity>().ShouldBeEmpty();
    }

    [Fact]
    public async Task GetServerTaskByIdAsync_WithoutSpace_AllowsSystemRead()
    {
        await using var db = CreateDbContext();
        var provider = new ServerTaskDataProvider(new EfRepository(db), db);
        AddTasks(db, new ServerTaskEntity { Id = 103, ProjectId = 11, SpaceId = null, State = TaskState.Success });
        await db.SaveChangesAsync();

        (await provider.GetServerTaskByIdAsync(103, CancellationToken.None, spaceId: null)).Id.ShouldBe(103);
    }

    [Fact]
    public async Task GetServerTasksByProjectAsync_WithSpace_FiltersItemsAndTotalCount()
    {
        await using var db = CreateDbContext();
        var provider = new ServerTaskDataProvider(new EfRepository(db), db);
        AddTasks(db,
            new ServerTaskEntity { Id = 101, ProjectId = 11, SpaceId = 5, State = TaskState.Success },
            new ServerTaskEntity { Id = 102, ProjectId = 11, SpaceId = 6, State = TaskState.Success },
            new ServerTaskEntity { Id = 103, ProjectId = 11, SpaceId = null, State = TaskState.Success },
            new ServerTaskEntity { Id = 104, ProjectId = 12, SpaceId = 5, State = TaskState.Success });
        await db.SaveChangesAsync();

        var (totalCount, items) = await provider.GetServerTasksByProjectAsync(
            11, null, 0, 30, CancellationToken.None, 5);

        totalCount.ShouldBe(1);
        items.ShouldHaveSingleItem().Id.ShouldBe(101);
    }

    [Fact]
    public async Task GetTaskListAsync_WithoutSpace_ReturnsTasksFromAllSpacesAndUnscopedTasks()
    {
        await using var db = CreateDbContext();
        var provider = new ServerTaskDataProvider(new EfRepository(db), db);
        var service = new ServerTaskService(provider, _activityLogs.Object, _logs.Object,
            Mock.Of<Squid.Core.Services.Deployments.ServerTask.Lease.IServerTaskLeaseDataProvider>(), new Squid.Core.Settings.ServerTask.ServerTaskSetting());
        AddTasks(db,
            new ServerTaskEntity { Id = 101, ProjectId = 11, SpaceId = 5, State = TaskState.Success },
            new ServerTaskEntity { Id = 102, ProjectId = 11, SpaceId = 6, State = TaskState.Success },
            new ServerTaskEntity { Id = 103, ProjectId = 11, SpaceId = null, State = TaskState.Success },
            new ServerTaskEntity { Id = 104, ProjectId = 12, SpaceId = 5, State = TaskState.Success });
        await db.SaveChangesAsync();

        var (totalCount, items) = await service.GetTaskListAsync(11, spaceId: null);

        totalCount.ShouldBe(3);
        items.OrderBy(task => task.Id).Select(task => (task.Id, task.SpaceId))
            .ShouldBe(new (int, int?)[] { (101, 5), (102, 6), (103, null) });
    }

    private static SquidDbContext CreateDbContext()
    {
        var options = new DbContextOptionsBuilder<SquidDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;

        return new SquidDbContext(options);
    }

    private static void AddTasks(SquidDbContext db, params ServerTaskEntity[] tasks)
        => db.Set<ServerTaskEntity>().AddRange(tasks);
}
