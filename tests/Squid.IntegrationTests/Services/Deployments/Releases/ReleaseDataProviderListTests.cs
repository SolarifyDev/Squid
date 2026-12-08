using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Release;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Requests.Deployments.Release;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Deployments.Releases;

/// <summary>
/// The release list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here with and without a role-scope frame, so a canonical list built beside it can never change what the legacy list sends; and the
/// canonical page built beside it: paging, count, newest-first ordering with an id tie-breaker, the channel and space filters and role scope.
/// </summary>
public class ReleaseDataProviderListTests : IntegrationTestBase<ReleaseDataProviderListTests>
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

    [Theory]
    [InlineData(0, 2, new[] { 4, 3 })]
    [InlineData(2, 2, new[] { 2, 1 })]
    [InlineData(4, 2, new int[0])]
    public async Task Page_IsNewestFirstWithAnIdTieBreaker_AndCountsEveryMatch(int skip, int take, int[] expectedOrdinals)
    {
        var ids = await SeedReleasesAsync(projectId: 7, channelId: 3, spaceId: 1, count: 4, sameCreatedDate: true);

        var page = await PageAsync(new ListReleasesRequest { SpaceId = 1, ProjectId = 7, Skip = skip, Take = take });

        page.TotalCount.ShouldBe(4);
        page.Items.Select(r => r.Id).ShouldBe(expectedOrdinals.Select(o => ids[o - 1]).ToList());
    }

    [Fact]
    public async Task Page_KeepsOnlyTheRequestSpace_TheProject_AndTheChannel()
    {
        var own = await SeedReleasesAsync(projectId: 7, channelId: 3, spaceId: 1, count: 1);
        await SeedReleasesAsync(projectId: 7, channelId: 3, spaceId: 2, count: 1);
        await SeedReleasesAsync(projectId: 8, channelId: 3, spaceId: 1, count: 1);
        await SeedReleasesAsync(projectId: 7, channelId: 4, spaceId: 1, count: 1);

        var page = await PageAsync(new ListReleasesRequest { SpaceId = 1, ProjectId = 7, ChannelId = 3, Take = 50 });

        page.Items.Select(r => r.Id).ShouldBe(own);
        page.TotalCount.ShouldBe(1);
    }

    [Theory]
    [InlineData(7, 2)]
    [InlineData(99, 0)]
    public async Task Page_IsNarrowedToTheCallersProjectScope(int scopedProjectId, int expectedCount)
    {
        await SeedReleasesAsync(projectId: 7, channelId: 3, spaceId: 1, count: 2);
        var frame = SqlCapture.Restricted(Permission.ReleaseView, new RoleScopeGrant(new HashSet<int> { scopedProjectId }, new HashSet<int>(), new HashSet<int>()));

        Squid.Message.Response.PagedResult<ReleaseEntity> page = null;

        await Run<IReleaseDataProvider, IResourceScopeContext>(async (provider, context) => page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetReleasePageAsync(new ListReleasesRequest { SpaceId = 1, ProjectId = 7, Take = 50 })));

        page.TotalCount.ShouldBe(expectedCount);
        page.Items.Count.ShouldBe(expectedCount);
    }

    private Task<Squid.Message.Response.PagedResult<ReleaseEntity>> PageAsync(ListReleasesRequest request) => Run<IReleaseDataProvider, Squid.Message.Response.PagedResult<ReleaseEntity>>(provider => provider.GetReleasePageAsync(request));

    private async Task<List<int>> SeedReleasesAsync(int projectId, int channelId, int spaceId, int count, bool sameCreatedDate = false)
    {
        var releases = Enumerable.Range(1, count).Select(i => new ReleaseEntity { Version = $"{projectId}.{channelId}.{spaceId}.{i}", ProjectId = projectId, ChannelId = channelId, SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow }).ToList();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var release in releases) await repository.InsertAsync(release);

            await unitOfWork.SaveChangesAsync();
        });

        var ids = releases.Select(r => r.Id).ToList();

        if (sameCreatedDate) await Run<IRepository>(repository => repository.ExecuteUpdateAsync<ReleaseEntity>(r => ids.Contains(r.Id), set => set.SetProperty(r => r.CreatedDate, new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero))));

        return ids;
    }
}
