using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Apps;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>A publish that waited while a newer one of the same app went online is left out. Through the real pipeline and PostgreSQL; a phase of the test's own right behind the question says whether the run went on.</summary>
public partial class PublishPackageIntegrationTests
{
    private sealed record Waiting(Space Space, int ProjectId, PublishAppResponseData Older, PublishAppResponseData Newer);

    private async Task<Waiting> TwoWaitingAsync()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var older = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = await ServerIdAsync(space), PackageId = PackageId, Version = "1.0.0" });
        var newer = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = older.ProjectId, PackageId = PackageId, Version = "1.0.1" });

        return new Waiting(space, older.ProjectId, older, newer);
    }

    private Task SetTaskAsync(int taskId, string state) => Run<IRepository>(r => r.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.State, state), CancellationToken.None));

    private Task<ServerTask> TaskAsync(int taskId) => QueryAsync(r => r.QueryNoTracking<ServerTask>(t => t.Id == taskId).SingleAsync());

    // Whether the run got past the question. The phase behind it ends the run, so that no server is needed.
    private async Task<bool> RunsAsync(int taskId)
    {
        var next = new NextPhase();

        await Run<IDeploymentTaskExecutor>(async executor =>
        {
            try
            {
                await executor.ProcessAsync(taskId, CancellationToken.None);
            }
            catch (NextPhase.Reached)
            {
            }
        }, builder => builder.RegisterInstance(next).As<IDeploymentPipelinePhase>().SingleInstance());

        return next.WasReached;
    }

    [Fact]
    public async Task AnOlderPublishThatWaited_IsLeftOut_AndSaysWhy()
    {
        var two = await TwoWaitingAsync();

        await SetTaskAsync(two.Newer.TaskId, TaskState.Success);

        (await RunsAsync(two.Older.TaskId)).ShouldBeFalse();

        var task = await TaskAsync(two.Older.TaskId);

        (task.State, task.StartTime, task.LeaseOwner).ShouldBe((TaskState.Cancelled, null, null), "nothing of it was started");
        task.CompletedTime.ShouldNotBeNull();
        task.ErrorMessage.ShouldContain("1.0.1");
        (await CountAsync<DeploymentCompletion>()).ShouldBe(0, "it is no success of its release, and no failure either");
        (await QueryAsync(r => r.QueryNoTracking<Event>(e => e.ServerTaskId == task.Id && e.Category == EventCategory.DeploymentCanceled).CountAsync())).ShouldBe(1);
        (await QueryAsync(r => r.QueryNoTracking<ServerTaskLog>(l => l.ServerTaskId == task.Id && l.MessageText == task.ErrorMessage).CountAsync())).ShouldBe(1);

        var app = await GetAppAsync(two.Space, two.ProjectId);

        (app.Status, app.Version).ShouldBe((AppStatus.Online, "1.0.1"));
        app.Versions.Single(v => v.Version == "1.0.0").Problem.ShouldSatisfyAllConditions(p => p.Code.ShouldBe(AppSetupResultCodes.Superseded), p => p.Detail.ShouldBe("1.0.1"));

        // Delivered once more, it stays as it ended.
        (await RunsAsync(two.Older.TaskId)).ShouldBeFalse();
        (await TaskAsync(two.Older.TaskId)).CompletedTime.ShouldBe(task.CompletedTime);
    }

    [Theory]
    [InlineData(TaskState.Failed)]
    [InlineData(TaskState.Cancelled)]
    [InlineData(TaskState.TimedOut)]
    [InlineData(TaskState.Pending)]
    public async Task ANewerOneThatDidNotGetOnline_LeavesTheOlderItsTurn(string newer)
    {
        var two = await TwoWaitingAsync();

        await SetTaskAsync(two.Newer.TaskId, newer);

        (await RunsAsync(two.Older.TaskId)).ShouldBeTrue();
    }

    [Theory]
    [InlineData("another environment")]
    [InlineData("another app")]
    [InlineData("without some of the steps")]
    public async Task ANewerOneForSomethingElse_LeavesTheOlderItsTurn(string what)
    {
        var two = await TwoWaitingAsync();

        await SetTaskAsync(two.Newer.TaskId, TaskState.Success);
        await Run<IRepository>(r => r.ExecuteUpdateAsync<Deployment>(d => d.Id == two.Newer.DeploymentId, s => s
            .SetProperty(d => d.EnvironmentId, d => what == "another environment" ? d.EnvironmentId + 1 : d.EnvironmentId)
            .SetProperty(d => d.ProjectId, d => what == "another app" ? d.ProjectId + 1 : d.ProjectId)
            .SetProperty(d => d.Json, d => what == "without some of the steps" ? "{\"SkipActionIds\":[1]}" : d.Json), CancellationToken.None));

        (await RunsAsync(two.Older.TaskId)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(5, true, "somebody wants that version at that time")]
    [InlineData(-5, false, "from its time on it waited like any other")]
    public async Task APublishPlannedForLater_IsLeftOutOnlyForOneMadeAfterItsTime(int minutesAfterTheNewer, bool runs, string because)
    {
        var two = await TwoWaitingAsync();
        var made = (await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.Id == two.Newer.DeploymentId).SingleAsync())).CreatedDate;
        var older = await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.Id == two.Older.DeploymentId).SingleAsync());

        // As the server stores it for a deployment with a time.
        var payload = DeploymentTargetFinder.ParseRequestPayload(older.Json);
        payload.QueueTime = made.AddMinutes(minutesAfterTheNewer);
        var json = JsonSerializer.Serialize(payload);

        await SetTaskAsync(two.Newer.TaskId, TaskState.Success);
        await Run<IRepository>(r => r.ExecuteUpdateAsync<Deployment>(d => d.Id == older.Id, s => s.SetProperty(d => d.Json, json), CancellationToken.None));

        (await RunsAsync(two.Older.TaskId)).ShouldBe(runs, because);
    }

    [Fact]
    public async Task GoingBack_IsANewPublish_AndNeverLeftOut()
    {
        var two = await TwoWaitingAsync();

        await SetTaskAsync(two.Older.TaskId, TaskState.Success);
        await SetTaskAsync(two.Newer.TaskId, TaskState.Success);

        var back = await PublishAppAsync(new PublishAppCommand { SpaceId = two.Space.SpaceId, ProjectId = two.ProjectId, PackageId = PackageId, Version = "1.0.0" });

        back.DeploymentId.ShouldBeGreaterThan(two.Newer.DeploymentId);
        (await RunsAsync(back.TaskId)).ShouldBeTrue();
    }

    [Fact]
    public async Task ARunThatGoesOnAfterAPause_IsNotLeftOut()
    {
        var two = await TwoWaitingAsync();

        await SetTaskAsync(two.Newer.TaskId, TaskState.Success);
        await SetTaskAsync(two.Older.TaskId, TaskState.Paused);

        (await RunsAsync(two.Older.TaskId)).ShouldBeTrue("it may have begun before the pause");
    }

    [Fact]
    public async Task ADeploymentOfAnOrdinaryProject_IsNeverLeftOut()
    {
        var two = await TwoWaitingAsync();

        await SetTaskAsync(two.Newer.TaskId, TaskState.Success);
        await Run<IRepository>(r => r.ExecuteUpdateAsync<Project>(p => p.Id == two.ProjectId, s => s.SetProperty(p => p.Json, "{}"), CancellationToken.None));

        (await RunsAsync(two.Older.TaskId)).ShouldBeTrue();
    }

    private sealed class NextPhase : IDeploymentPipelinePhase
    {
        public bool WasReached { get; private set; }

        public int Order => 211;

        public Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
        {
            WasReached = true;

            throw new Reached();
        }

        public sealed class Reached() : Exception("the run went on");
    }
}
