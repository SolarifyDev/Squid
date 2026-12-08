using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Response;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;

namespace Squid.IntegrationTests.Services.Deployments.ServerTasks;

/// <summary>
/// The project task list queries against real Postgres: the legacy SQL from main plus the Runbook exclusion, pinned with and without role
/// scopes, and canonical paging, count, ordering with an id tie-breaker, project and state filters, and role scopes.
/// </summary>
public class ServerTaskDataProviderListTests : IntegrationTestBase<ServerTaskDataProviderListTests>
{
    public ServerTaskDataProviderListTests() : base("ServerTaskDataProviderList", "squid_it_server_task_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM server_task AS s
            WHERE s.project_id = @__projectId_0 AND (s.server_task_type <> 'Runbook' OR s.server_task_type IS NULL) AND s.state = @__state_1
            ---
            SELECT s.id, s.batch_id, s.business_process_state, s.completed_time, s.concurrency_tag, s.created_by, s.created_date, s.data_version, s.description, s.duration_seconds, s.environment_id, s.error_message, s.has_pending_interruptions, s.has_warnings_or_errors, s.json, s.job_id, s.last_modified_by, s.last_modified_date, s.lease_owner, s.lease_renewed_at, s.name, s.parent_server_task_id, s.priority_time, s.project_id, s.queue_time, s.server_node_id, s.server_task_type, s.space_id, s.start_time, s.state, s.state_order, s.weight
            FROM server_task AS s
            WHERE s.project_id = @__projectId_0 AND (s.server_task_type <> 'Runbook' OR s.server_task_type IS NULL) AND s.state = @__state_1
            ORDER BY s.queue_time DESC
            LIMIT @__p_3 OFFSET @__p_2
            """
        },
        {
            true,
            """
            -- resource-scope-visibility

            SELECT p.id AS "Id", p.project_group_id AS "ProjectGroupId"
            FROM project AS p
            WHERE p.id = ANY (@__projectIds_0) OR p.project_group_id = ANY (@__groupIds_1)
            ---
            SELECT count(*)::int
            FROM server_task AS s
            WHERE s.project_id = @__projectId_0 AND (s.server_task_type <> 'Runbook' OR s.server_task_type IS NULL) AND s.state = @__state_1 AND (s.project_id <= 0 OR s.project_id = 101)
            ---
            SELECT s.id, s.batch_id, s.business_process_state, s.completed_time, s.concurrency_tag, s.created_by, s.created_date, s.data_version, s.description, s.duration_seconds, s.environment_id, s.error_message, s.has_pending_interruptions, s.has_warnings_or_errors, s.json, s.job_id, s.last_modified_by, s.last_modified_date, s.lease_owner, s.lease_renewed_at, s.name, s.parent_server_task_id, s.priority_time, s.project_id, s.queue_time, s.server_node_id, s.server_task_type, s.space_id, s.start_time, s.state, s.state_order, s.weight
            FROM server_task AS s
            WHERE s.project_id = @__projectId_0 AND (s.server_task_type <> 'Runbook' OR s.server_task_type IS NULL) AND s.state = @__state_1 AND (s.project_id <= 0 OR s.project_id = 101)
            ORDER BY s.queue_time DESC
            LIMIT @__p_3 OFFSET @__p_2
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyPagingQuery_PreservesMainSqlWithTheRunbookExclusion(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.TaskView, new RoleScopeGrant(new HashSet<int> { 101 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IServerTaskDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetServerTasksByProjectAsync(7, "Success", 10, 5)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }

    [Theory]
    [InlineData(0, 2, new[] { 4, 3 })]
    [InlineData(2, 2, new[] { 2, 1 })]
    [InlineData(4, 2, new int[0])]
    public async Task Page_IsMostRecentlyQueuedFirstWithAnIdTieBreaker_AndCountsEveryMatch(int skip, int take, int[] expectedOrdinals)
    {
        var ids = await SeedTasksAsync(projectId: 7, state: "Success", count: 4);
        await SeedTasksAsync(projectId: 7, state: "Success", count: 1, taskType: RunbookTaskTypes.Runbook);

        var page = await PageAsync(new ListServerTasksRequest { ProjectId = 7, Skip = skip, Take = take });

        page.TotalCount.ShouldBe(4);
        page.Items.Select(t => t.Id).ShouldBe(expectedOrdinals.Select(o => ids[o - 1]).ToList());
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData("Success", 1)]
    [InlineData("Failed", 0)]
    public async Task Page_KeepsOnlyTheProject_AndTheState(string state, int expectedCount)
    {
        await SeedTasksAsync(projectId: 7, state: "Success", count: 1);
        await SeedTasksAsync(projectId: 7, state: "Pending", count: 1);
        await SeedTasksAsync(projectId: 8, state: "Success", count: 1);

        var page = await PageAsync(new ListServerTasksRequest { ProjectId = 7, State = state, Take = 50 });

        page.TotalCount.ShouldBe(expectedCount);
        page.Items.ShouldAllBe(t => t.ProjectId == 7);
    }

    [Theory]
    [InlineData(7, 2)]
    [InlineData(99, 0)]
    public async Task Page_IsNarrowedToTheCallersProjectScope(int scopedProjectId, int expectedCount)
    {
        await SeedTasksAsync(projectId: 7, state: "Success", count: 2);
        var frame = SqlCapture.Restricted(Permission.TaskView, new RoleScopeGrant(new HashSet<int> { scopedProjectId }, new HashSet<int>(), new HashSet<int>()));
        PagedResult<ServerTaskEntity> page = null;

        await Run<IServerTaskDataProvider, IResourceScopeContext>(async (provider, context) => page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetServerTaskPageAsync(new ListServerTasksRequest { ProjectId = 7, Take = 50 })));

        page.TotalCount.ShouldBe(expectedCount);
        page.Items.Count.ShouldBe(expectedCount);
    }

    private Task<PagedResult<ServerTaskEntity>> PageAsync(ListServerTasksRequest request) => Run<IServerTaskDataProvider, PagedResult<ServerTaskEntity>>(provider => provider.GetServerTaskPageAsync(request));

    // Every task gets the same queue time, so the order is decided by the id tie-breaker alone.
    private async Task<List<int>> SeedTasksAsync(int projectId, string state, int count, string taskType = "Deploy")
    {
        var queueTime = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var tasks = Enumerable.Range(1, count).Select(i => new ServerTaskEntity { Name = $"task-{projectId}-{state}-{i}", Description = string.Empty, State = state, QueueTime = queueTime, ProjectId = projectId, ServerTaskType = taskType, BusinessProcessState = "Queued", ConcurrencyTag = string.Empty, ErrorMessage = string.Empty, JSON = "{}", SpaceId = 1 }).ToList();

        await Run<IServerTaskDataProvider>(async provider =>
        {
            foreach (var task in tasks) await provider.AddServerTaskAsync(task);
        });

        return tasks.Select(t => t.Id).ToList();
    }
}
