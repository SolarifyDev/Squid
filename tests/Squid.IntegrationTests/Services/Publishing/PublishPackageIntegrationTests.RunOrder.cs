using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Of two publishes made at once the older may wait, and then it runs last: what is said of the app follows the server, not the ids.</summary>
public partial class PublishPackageIntegrationTests
{
    private static readonly DateTimeOffset Noon = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed record TwoPublishes(Space Space, int ProjectId, PublishAppResponseData Older, PublishAppResponseData Newer);

    // 1.0.0 is made first and 1.0.1 a minute later. Both are pending until the test says how they ran.
    private async Task<TwoPublishes> PublishTwoAsync()
    {
        var space = await SetUpAsync();

        await PushAsync(space.SpaceId, StaticSite("one"), "1.0.0");
        await PushAsync(space.SpaceId, StaticSite("two"), "1.0.1");

        var older = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, Name = "Shop", MachineId = await ServerIdAsync(space), PackageId = PackageId, Version = "1.0.0" });
        var newer = await PublishAppAsync(new PublishAppCommand { SpaceId = space.SpaceId, ProjectId = older.ProjectId, PackageId = PackageId, Version = "1.0.1" });

        await MadeAtAsync(older.DeploymentId, Noon);
        await MadeAtAsync(newer.DeploymentId, Noon.AddMinutes(1));

        return new TwoPublishes(space, older.ProjectId, older, newer);
    }

    private Task MadeAtAsync(int deploymentId, DateTimeOffset at) => Run<IRepository>(r => r.ExecuteUpdateAsync<Deployment>(d => d.Id == deploymentId, s => s.SetProperty(d => d.CreatedDate, at), CancellationToken.None));

    private Task RanAsync(int taskId, string state, int? startedAfterMinutes, string failure = null)
    {
        var started = startedAfterMinutes is { } minutes ? Noon.AddMinutes(minutes) : (DateTimeOffset?)null;
        var json = failure == null ? null : PublishOutcomeJson.With(null, new PublishOutcome { MachineId = 1, FailureCode = failure });

        return Run<IRepository>(r => r.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.State, state).SetProperty(t => t.StartTime, started).SetProperty(t => t.JSON, json), CancellationToken.None));
    }

    private Task<(bool IsOnline, int? VariableSnapshotId)> OnlineVariablesAsync(TwoPublishes two) => Run<IAppPlacementDataProvider, (bool, int?)>(p => p.FindOnlineVariablesAsync(two.ProjectId, two.Older.EnvironmentId, CancellationToken.None));

    [Theory]
    [InlineData(10, 5, "1.0.0")]
    [InlineData(5, 10, "1.0.1")]
    [InlineData(5, 5, "1.0.1")]
    [InlineData(null, null, "1.0.1")]
    public async Task TheVersionThatRanLast_IsTheOneOnline(int? olderStarted, int? newerStarted, string online)
    {
        var two = await PublishTwoAsync();

        await RanAsync(two.Older.TaskId, TaskState.Success, olderStarted);
        await RanAsync(two.Newer.TaskId, TaskState.Success, newerStarted);
        await Run<IRepository>(r => r.ExecuteUpdateAsync<Deployment>(d => d.ProjectId == two.ProjectId, s => s.SetProperty(d => d.VariableSetSnapshotId, d => d.Id), CancellationToken.None));

        var app = await GetAppAsync(two.Space, two.ProjectId);
        var running = online == "1.0.0" ? two.Older : two.Newer;

        (app.Status, app.Version, app.LastTaskId).ShouldBe((AppStatus.Online, online, (int?)running.TaskId));
        (await GetAppsAsync(two.Space)).Single().Version.ShouldBe(online);
        app.Versions.Select(v => (v.Version, v.IsOnline, v.CanGoBackTo)).ShouldBe([("1.0.1", online == "1.0.1", online != "1.0.1"), ("1.0.0", online == "1.0.0", online != "1.0.0")], "the way back leads to the other one");
        (await OnlineVariablesAsync(two)).ShouldBe((true, running.DeploymentId));
    }

    [Theory]
    [InlineData(TaskState.Pending, null, AppStatus.Publishing, null)]
    [InlineData(TaskState.Executing, 10, AppStatus.Publishing, null)]
    [InlineData(TaskState.Cancelling, 10, AppStatus.Publishing, null)]
    [InlineData(TaskState.Paused, 10, AppStatus.NeedsAttention, AppProblemCodes.Waiting)]
    [InlineData(TaskState.Failed, 10, AppStatus.NeedsAttention, PublishFailureCodes.NoAnswer)]
    [InlineData(TaskState.Cancelled, null, AppStatus.Online, null)]
    public async Task AnOlderPublishThatWaitedForANewer_IsNotForgotten(string state, int? started, AppStatus status, string problem)
    {
        var two = await PublishTwoAsync();

        await RanAsync(two.Newer.TaskId, TaskState.Success, 5);
        await RanAsync(two.Older.TaskId, state, started, state == TaskState.Failed ? PublishFailureCodes.NoAnswer : null);

        var app = await GetAppAsync(two.Space, two.ProjectId);

        (app.Status, app.Version, app.Problem?.Code).ShouldBe((status, "1.0.1", problem));
        app.LastTaskId.ShouldBe(status == AppStatus.Online ? two.Newer.TaskId : two.Older.TaskId);
        (await GetAppsAsync(two.Space)).Single().Status.ShouldBe(status);
        (await OnlineVariablesAsync(two)).IsOnline.ShouldBeTrue();
    }

    [Fact]
    public async Task TwoThatAreBothStillToRun_AreDescribedByTheNewer()
    {
        var two = await PublishTwoAsync();

        await RanAsync(two.Older.TaskId, TaskState.Executing, 5);

        (await GetAppAsync(two.Space, two.ProjectId)).LastTaskId.ShouldBe(two.Newer.TaskId);
    }

    [Fact]
    public async Task ManyDeployments_AreAnsweredWithOneRead()
    {
        const int apps = 40, each = 500;

        var two = await PublishTwoAsync();

        // In every app the last one made ran first: any answer by the id is wrong in all of them.
        await SeedManyAsync(two, apps, each);

        var ids = await QueryAsync(r => r.QueryNoTracking<Project>(p => p.Name.StartsWith("many-")).Select(p => p.Id).ToListAsync());
        var capture = new SqlCapture();
        List<AppPublish> publishes = null;

        await Run<IAppQueryDataProvider>(async p => publishes = await p.GetLatestPublishesAsync(ids, CancellationToken.None), capture.Registration(await ConnectionStringAsync()));

        capture.Commands.Count.ShouldBe(1, string.Join("\n---\n", capture.Commands));
        publishes.Count.ShouldBe(apps);

        foreach (var publish in publishes)
            publish.DeploymentId.ShouldBe(await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.ProjectId == publish.ProjectId).MinAsync(d => d.Id)));
    }

    // Copies of the app, each with deployments made one minute after the other whose tasks started in the opposite order.
    private async Task SeedManyAsync(TwoPublishes two, int apps, int each)
    {
        await ExecuteAsync($"""
            INSERT INTO project (name, slug, is_disabled, variable_set_id, deployment_process_id, project_group_id, lifecycle_id, auto_create_release, json, included_library_variable_set_ids, discrete_channel_release, space_id)
            SELECT 'many-' || n, 'many-' || n, is_disabled, variable_set_id, deployment_process_id, project_group_id, lifecycle_id, auto_create_release, json, included_library_variable_set_ids, discrete_channel_release, space_id
            FROM project, generate_series(1, {apps}) n WHERE id = {two.ProjectId}
            """);
        await ExecuteAsync($"""
            INSERT INTO server_task (name, description, queue_time, start_time, state, has_warnings_or_errors, duration_seconds, project_id, environment_id, batch_id)
            SELECT 'many', '', now(), timestamptz '2026-12-01 12:00:00Z' - n * interval '1 minute', 'Success', false, 0, p.id, {two.Older.EnvironmentId}, n
            FROM project p, generate_series(1, {each}) n WHERE p.name LIKE 'many-%'
            """);
        await ExecuteAsync($"""
            INSERT INTO deployment (name, task_id, space_id, channel_id, project_id, release_id, environment_id, machine_id, json, deployed_by, deployed_to_machine_ids, created_date)
            SELECT 'many', t.id, d.space_id, d.channel_id, t.project_id, d.release_id, d.environment_id, d.machine_id, d.json, d.deployed_by, d.deployed_to_machine_ids, timestamptz '2026-11-01 12:00:00Z' + t.batch_id * interval '1 minute'
            FROM deployment d, server_task t WHERE d.id = {two.Older.DeploymentId} AND t.name = 'many' ORDER BY t.batch_id
            """);
        await ExecuteAsync("ANALYZE");
    }
}
