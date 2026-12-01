using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Variables;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.Variable;

/// <summary>
/// The variable set list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class VariableSetDataProviderListTests : TestBase
{
    public VariableSetDataProviderListTests() : base("VariableSetDataProviderList", "squid_it_variable_set_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM variable_set AS v
            WHERE v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2
            ---
            SELECT v.id, v.created_by, v.created_date, v.description, v.last_modified_by, v.last_modified_date, v.name, v.owner_id, v.owner_type, v.related_document_ids, v.space_id, v.version
            FROM variable_set AS v
            WHERE v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2
            LIMIT @__p_3 OFFSET @__p_3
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
            FROM variable_set AS v
            WHERE v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2 AND (v.owner_type <> 1 OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
            END <= 0 OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
            END = 301)
            ---
            SELECT v.id, v.created_by, v.created_date, v.description, v.last_modified_by, v.last_modified_date, v.name, v.owner_id, v.owner_type, v.related_document_ids, v.space_id, v.version
            FROM variable_set AS v
            WHERE v.owner_type = @__ownerType_Value_0 AND v.owner_id = @__ownerId_Value_1 AND v.space_id = @__spaceId_Value_2 AND (v.owner_type <> 1 OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
            END <= 0 OR CASE
                WHEN v.owner_type = 1 THEN v.owner_id
            END = 301)
            LIMIT @__p_3 OFFSET @__p_3
            """
        }
    };

    [Theory]
    [MemberData(nameof(LegacySql))]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent(bool scoped, string expected)
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var frame = scoped ? SqlCapture.Restricted(Permission.VariableView, new RoleScopeGrant(new HashSet<int> { 301 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IVariableDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetVariableSetPagingAsync(VariableSetOwnerType.Project, 7, 1, "kw", 2, 10)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
