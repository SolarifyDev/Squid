using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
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
public class ChannelDataProviderListTests : IntegrationTestBase<ChannelDataProviderListTests>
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

    [Theory]
    [InlineData(1, null, null, 0, 30, false, new[] { "c", "b", "a" }, 3)]
    [InlineData(1, null, null, 1, 1, false, new[] { "b" }, 3)]
    [InlineData(1, 11, null, 0, 30, false, new[] { "b", "a" }, 2)]
    [InlineData(1, null, "c", 0, 30, false, new[] { "c" }, 1)]
    [InlineData(2, null, null, 0, 30, false, new[] { "other" }, 1)]
    [InlineData(3, null, null, 0, 30, false, new string[0], 0)]
    [InlineData(1, null, null, 0, 30, true, new[] { "b", "a" }, 2)]
    public async Task CanonicalPage_IsTheSpacesChannels_FilteredByProjectKeywordAndRoleScope_NewestFirst_AndCountedWholly(int spaceId, int? projectId, string keyword, int skip, int take, bool scopedToProject11, string[] expectedNames, int expectedTotal)
    {
        await SeedAsync(("a", 11, 1), ("b", 11, 1), ("c", 12, 1), ("other", 13, 2));
        var frame = scopedToProject11 ? SqlCapture.Restricted(Permission.ChannelView, new RoleScopeGrant(new HashSet<int> { 11 }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IChannelDataProvider, IResourceScopeContext>(async (provider, context) =>
        {
            var page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetChannelPageAsync(projectId, spaceId, keyword, skip, take)).ConfigureAwait(false);

            page.Items.Select(c => c.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task GetByIdInSpace_FindsAChannelOnlyInItsOwnSpace(int spaceId, bool expectedFound)
    {
        var ids = await SeedAsync(("only-in-1", 11, 1));

        await Run<IChannelDataProvider>(async provider => (await provider.GetChannelByIdInSpaceAsync(ids["only-in-1"], spaceId).ConfigureAwait(false) != null).ShouldBe(expectedFound));
    }

    private async Task<Dictionary<string, int>> SeedAsync(params (string Name, int ProjectId, int SpaceId)[] channels)
    {
        var ids = new Dictionary<string, int>();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (name, projectId, spaceId) in channels)
            {
                var channel = new Channel { Name = name, Slug = $"{name}-{Guid.NewGuid():N}", ProjectId = projectId, SpaceId = spaceId };

                await repository.InsertAsync(channel).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

                ids[name] = channel.Id;
            }
        });

        return ids;
    }
}
