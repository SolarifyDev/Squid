using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.ProjectGroup;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.ProjectGroups;

/// <summary>
/// The project group list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class ProjectGroupDataProviderListTests : TestBase
{
    public ProjectGroupDataProviderListTests() : base("ProjectGroupDataProviderList", "squid_it_project_group_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM project_group AS p
            WHERE p.space_id = @__spaceId_Value_0
            ---
            SELECT p.id, p.created_by, p.created_date, p.description, p.last_modified_by, p.last_modified_date, p.name, p.slug, p.space_id
            FROM project_group AS p
            WHERE p.space_id = @__spaceId_Value_0
            LIMIT @__p_2 OFFSET @__p_1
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
            FROM project_group AS p
            WHERE p.space_id = @__spaceId_Value_0 AND (p.id <= 0 OR p.id = 201)
            ---
            SELECT p.id, p.created_by, p.created_date, p.description, p.last_modified_by, p.last_modified_date, p.name, p.slug, p.space_id
            FROM project_group AS p
            WHERE p.space_id = @__spaceId_Value_0 AND (p.id <= 0 OR p.id = 201)
            LIMIT @__p_2 OFFSET @__p_1
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.ProjectView, new RoleScopeGrant(new HashSet<int>(), new HashSet<int> { 201 }, new HashSet<int>())) : null;

        await Run<IProjectGroupDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetProjectGroupPagingAsync(1, 3, 10)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
