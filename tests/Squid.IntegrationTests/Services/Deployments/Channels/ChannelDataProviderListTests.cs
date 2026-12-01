using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Channels;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Services.Deployments.Channels;

/// <summary>
/// The channel list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends.
/// </summary>
public class ChannelDataProviderListTests : TestBase
{
    public ChannelDataProviderListTests() : base("ChannelDataProviderList", "squid_it_channel_list")
    {
    }

    public static TheoryData<bool, string> LegacySql => new()
    {
        {
            false,
            """
            SELECT count(*)::int
            FROM channel AS c
            WHERE c.project_id = @__projectId_Value_0 AND c.space_id = @__spaceId_Value_1 AND c.name LIKE @__keyword_2_contains
            ---
            SELECT c.id, c.created_by, c.created_date, c.description, c.is_default, c.last_modified_by, c.last_modified_date, c.lifecycle_id, c.name, c.project_id, c.slug, c.space_id
            FROM channel AS c
            WHERE c.project_id = @__projectId_Value_0 AND c.space_id = @__spaceId_Value_1 AND c.name LIKE @__keyword_2_contains
            ORDER BY c.id DESC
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
            FROM channel AS c
            WHERE c.project_id = @__projectId_Value_0 AND c.space_id = @__spaceId_Value_1 AND c.name LIKE @__keyword_2_contains AND (c.project_id <= 0 OR c.project_id = 301)
            ---
            SELECT c.id, c.created_by, c.created_date, c.description, c.is_default, c.last_modified_by, c.last_modified_date, c.lifecycle_id, c.name, c.project_id, c.slug, c.space_id
            FROM channel AS c
            WHERE c.project_id = @__projectId_Value_0 AND c.space_id = @__spaceId_Value_1 AND c.name LIKE @__keyword_2_contains AND (c.project_id <= 0 OR c.project_id = 301)
            ORDER BY c.id DESC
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
        var frame = scoped ? SqlCapture.Restricted(Permission.ChannelView, new RoleScopeGrant(new HashSet<int> { 301 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IChannelDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetChannelPagingAsync(7, 1, "kw", 2, 10)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
