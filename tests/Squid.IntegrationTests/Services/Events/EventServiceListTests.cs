using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Events;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Requests.Events;

namespace Squid.IntegrationTests.Services.Events;

/// <summary>
/// The event feed queries against real Postgres: the legacy keyset query's SQL, captured from the unmodified service on main and pinned
/// here with and without a role-scope frame and with every filter set, so a canonical list built beside it can never change what the legacy
/// feed sends.
/// </summary>
public class EventServiceListTests : TestBase
{
    public EventServiceListTests() : base("EventServiceList", "squid_it_event_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT e.id, e.api_key_id, e.category, e.deployment_id, e.document_id, e.environment_id, e.established_with, e.machine_id, e.occurred, e.project_id, e.references_json, e.release_id, e.server_task_id, e.space_id, e.user_agent, e.user_id, e.username
            FROM event AS e
            WHERE e.space_id = @__request_SpaceId_Value_0 AND e.project_id = @__request_ProjectId_1 AND e.release_id = @__request_ReleaseId_2 AND e.deployment_id = @__request_DeploymentId_3 AND e.environment_id = @__request_EnvironmentId_4 AND e.machine_id = @__request_MachineId_5 AND e.document_id = @__request_DocumentId_6 AND e.references_json @> @__DocumentTypeFilter_8 AND e.id < @__request_BeforeId_Value_9
            ORDER BY e.id DESC
            LIMIT @__p_10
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
            SELECT e.id, e.api_key_id, e.category, e.deployment_id, e.document_id, e.environment_id, e.established_with, e.machine_id, e.occurred, e.project_id, e.references_json, e.release_id, e.server_task_id, e.space_id, e.user_agent, e.user_id, e.username
            FROM event AS e
            WHERE e.space_id = @__request_SpaceId_Value_0 AND e.project_id = @__request_ProjectId_1 AND e.release_id = @__request_ReleaseId_2 AND e.deployment_id = @__request_DeploymentId_3 AND e.environment_id = @__request_EnvironmentId_4 AND e.machine_id = @__request_MachineId_5 AND e.document_id = @__request_DocumentId_6 AND e.references_json @> @__DocumentTypeFilter_8 AND e.id < @__request_BeforeId_Value_9 AND (e.project_id IS NULL OR e.project_id <= 0 OR e.project_id = 101)
            ORDER BY e.id DESC
            LIMIT @__p_10
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyKeysetQuery_SendsExactlyTheSqlMainSent(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.ProjectView, new RoleScopeGrant(new HashSet<int> { 101 }, new HashSet<int>(), new HashSet<int>())) : null;
        var request = new GetEventsRequest { SpaceId = 1, ProjectId = 2, ReleaseId = 3, DeploymentId = 4, EnvironmentId = 5, MachineId = 6, DocumentType = "Channel", DocumentId = 7, BeforeId = 8, Take = 9 };

        await Run<IEventService, IResourceScopeContext>((service, context) => SqlCapture.InFrameAsync(context, frame, () => service.GetEventsAsync(request)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
