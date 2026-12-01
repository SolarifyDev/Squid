using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Release;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.Releases;

/// <summary>
/// The release list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class ReleaseDataProviderListTests : TestBase
{
    public ReleaseDataProviderListTests() : base("ReleaseDataProviderList", "squid_it_release_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM release AS r
            WHERE r.channel_id = @__channelId_Value_0 AND r.project_id = @__projectId_1
            ---
            SELECT r.id, r.channel_id, r.created_by, r.created_date, r.last_modified_by, r.last_modified_date, r.project_deployment_process_snapshot_id, r.project_id, r.project_variable_set_snapshot_id, r.release_notes, r.space_id, r.version
            FROM release AS r
            WHERE r.channel_id = @__channelId_Value_0 AND r.project_id = @__projectId_1
            ORDER BY r.created_date DESC
            LIMIT @__p_2 OFFSET @__p_2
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
            FROM release AS r
            WHERE r.channel_id = @__channelId_Value_0 AND r.project_id = @__projectId_1 AND (r.project_id <= 0 OR r.project_id = 101)
            ---
            SELECT r.id, r.channel_id, r.created_by, r.created_date, r.last_modified_by, r.last_modified_date, r.project_deployment_process_snapshot_id, r.project_id, r.project_variable_set_snapshot_id, r.release_notes, r.space_id, r.version
            FROM release AS r
            WHERE r.channel_id = @__channelId_Value_0 AND r.project_id = @__projectId_1 AND (r.project_id <= 0 OR r.project_id = 101)
            ORDER BY r.created_date DESC
            LIMIT @__p_2 OFFSET @__p_2
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.ReleaseView, new RoleScopeGrant(new HashSet<int> { 101 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IReleaseDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetReleasesAsync(2, 10, 7, 3)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
