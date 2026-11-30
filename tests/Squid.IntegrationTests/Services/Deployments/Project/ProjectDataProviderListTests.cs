using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Project;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.Project;

/// <summary>
/// The project list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class ProjectDataProviderListTests : TestBase
{
    public ProjectDataProviderListTests() : base("ProjectDataProviderList", "squid_it_project_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM project AS p
            WHERE p.space_id = @__spaceId_Value_0 AND (p.name LIKE @__keyword_1_contains OR p.slug LIKE @__keyword_1_contains)
            ---
            SELECT p.id, p.allow_ignore_channel_rules, p.auto_create_release, p.cloned_from_project_id, p.created_by, p.created_date, p.deployment_process_id, p.deployment_settings_json, p.discrete_channel_release, p.included_library_variable_set_ids, p.is_disabled, p.json, p.last_modified_by, p.last_modified_date, p.lifecycle_id, p.name, p.project_group_id, p.slug, p.space_id, p.variable_set_id
            FROM project AS p
            WHERE p.space_id = @__spaceId_Value_0 AND (p.name LIKE @__keyword_1_contains OR p.slug LIKE @__keyword_1_contains)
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
            FROM project AS p
            WHERE p.space_id = @__spaceId_Value_0 AND (p.name LIKE @__keyword_1_contains OR p.slug LIKE @__keyword_1_contains) AND (p.id <= 0 OR p.id = 101)
            ---
            SELECT p.id, p.allow_ignore_channel_rules, p.auto_create_release, p.cloned_from_project_id, p.created_by, p.created_date, p.deployment_process_id, p.deployment_settings_json, p.discrete_channel_release, p.included_library_variable_set_ids, p.is_disabled, p.json, p.last_modified_by, p.last_modified_date, p.lifecycle_id, p.name, p.project_group_id, p.slug, p.space_id, p.variable_set_id
            FROM project AS p
            WHERE p.space_id = @__spaceId_Value_0 AND (p.name LIKE @__keyword_1_contains OR p.slug LIKE @__keyword_1_contains) AND (p.id <= 0 OR p.id = 101)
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
        var frame = scoped ? SqlCapture.Restricted(Permission.ProjectView, new RoleScopeGrant(new HashSet<int> { 101 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IProjectDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetProjectPagingAsync(1, 3, 10, "abc")), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
