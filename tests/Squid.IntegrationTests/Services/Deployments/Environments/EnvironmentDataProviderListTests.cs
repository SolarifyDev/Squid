using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Environments;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.Environments;

/// <summary>
/// The environment list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class EnvironmentDataProviderListTests : TestBase
{
    public EnvironmentDataProviderListTests() : base("EnvironmentDataProviderList", "squid_it_environment_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM environment AS e
            WHERE e.space_id = @__spaceId_Value_0
            ---
            SELECT e.id, e.allow_dynamic_infrastructure, e.created_by, e.created_date, e.description, e.last_modified_by, e.last_modified_date, e.name, e.slug, e.sort_order, e.space_id, e.use_guided_failure
            FROM environment AS e
            WHERE e.space_id = @__spaceId_Value_0
            LIMIT @__p_2 OFFSET @__p_1
            """
        },
        {
            true,
            """
            SELECT count(*)::int
            FROM environment AS e
            WHERE e.space_id = @__spaceId_Value_0 AND (e.id <= 0 OR e.id = 301)
            ---
            SELECT e.id, e.allow_dynamic_infrastructure, e.created_by, e.created_date, e.description, e.last_modified_by, e.last_modified_date, e.name, e.slug, e.sort_order, e.space_id, e.use_guided_failure
            FROM environment AS e
            WHERE e.space_id = @__spaceId_Value_0 AND (e.id <= 0 OR e.id = 301)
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
        var frame = scoped ? SqlCapture.Restricted(Permission.EnvironmentView, new RoleScopeGrant(new HashSet<int>(), new HashSet<int>(), new HashSet<int> { 301 })) : null;

        await Run<IEnvironmentDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetEnvironmentPagingAsync(1, 3, 10)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
