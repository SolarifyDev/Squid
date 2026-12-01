using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.ServerTasks;

/// <summary>
/// The task list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class ServerTaskDataProviderListTests : TestBase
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
            WHERE s.project_id = @__projectId_0 AND s.state = @__state_1
            ---
            SELECT s.id, s.batch_id, s.business_process_state, s.completed_time, s.concurrency_tag, s.created_by, s.created_date, s.data_version, s.description, s.duration_seconds, s.environment_id, s.error_message, s.has_pending_interruptions, s.has_warnings_or_errors, s.json, s.job_id, s.last_modified_by, s.last_modified_date, s.lease_owner, s.lease_renewed_at, s.name, s.parent_server_task_id, s.priority_time, s.project_id, s.queue_time, s.server_node_id, s.server_task_type, s.space_id, s.start_time, s.state, s.state_order, s.weight
            FROM server_task AS s
            WHERE s.project_id = @__projectId_0 AND s.state = @__state_1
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
            WHERE s.project_id = @__projectId_0 AND s.state = @__state_1 AND (s.project_id <= 0 OR s.project_id = 101)
            ---
            SELECT s.id, s.batch_id, s.business_process_state, s.completed_time, s.concurrency_tag, s.created_by, s.created_date, s.data_version, s.description, s.duration_seconds, s.environment_id, s.error_message, s.has_pending_interruptions, s.has_warnings_or_errors, s.json, s.job_id, s.last_modified_by, s.last_modified_date, s.lease_owner, s.lease_renewed_at, s.name, s.parent_server_task_id, s.priority_time, s.project_id, s.queue_time, s.server_node_id, s.server_task_type, s.space_id, s.start_time, s.state, s.state_order, s.weight
            FROM server_task AS s
            WHERE s.project_id = @__projectId_0 AND s.state = @__state_1 AND (s.project_id <= 0 OR s.project_id = 101)
            ORDER BY s.queue_time DESC
            LIMIT @__p_3 OFFSET @__p_2
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.TaskView, new RoleScopeGrant(new HashSet<int> { 101 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IServerTaskDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetServerTasksByProjectAsync(7, "Success", 10, 5)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
