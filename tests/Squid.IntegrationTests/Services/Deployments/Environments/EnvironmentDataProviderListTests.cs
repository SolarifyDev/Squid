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
/// The one column added since, <c>is_protected</c>, is read because every environment response shows it.
/// </summary>
public class EnvironmentDataProviderListTests : IntegrationTestBase<EnvironmentDataProviderListTests>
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
            SELECT e.id, e.allow_dynamic_infrastructure, e.created_by, e.created_date, e.description, e.is_protected, e.last_modified_by, e.last_modified_date, e.name, e.slug, e.sort_order, e.space_id, e.use_guided_failure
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
            WHERE e.space_id = @__spaceId_Value_0 AND (e.id <= 0 OR e.id = ANY (@__listed_1))
            ---
            SELECT e.id, e.allow_dynamic_infrastructure, e.created_by, e.created_date, e.description, e.is_protected, e.last_modified_by, e.last_modified_date, e.name, e.slug, e.sort_order, e.space_id, e.use_guided_failure
            FROM environment AS e
            WHERE e.space_id = @__spaceId_Value_0 AND (e.id <= 0 OR e.id = ANY (@__listed_1))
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
        var frame = scoped ? SqlCapture.Restricted(Permission.EnvironmentView, new RoleScopeGrant(new HashSet<int>(), new HashSet<int>(), new HashSet<int> { 301 })) : null;

        await Run<IEnvironmentDataProvider, IResourceScopeContext>((provider, context) => SqlCapture.InFrameAsync(context, frame, () => provider.GetEnvironmentPagingAsync(1, 3, 10)), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }

    [Theory]
    [InlineData(1, 0, 30, false, new[] { "dev", "staging", "production" }, 3)]
    [InlineData(1, 1, 1, false, new[] { "staging" }, 3)]
    [InlineData(2, 0, 30, false, new[] { "other" }, 1)]
    [InlineData(3, 0, 30, false, new string[0], 0)]
    [InlineData(1, 0, 30, true, new[] { "staging" }, 1)]
    public async Task CanonicalPage_IsTheSpacesEnvironments_FilteredByRoleScope_OrderedBySortOrderThenId_AndCountedWholly(int spaceId, int skip, int take, bool scopedToStaging, string[] expectedNames, int expectedTotal)
    {
        var ids = await SeedAsync(("production", 1, 3), ("dev", 1, 1), ("staging", 1, 2), ("other", 2, 0));
        var frame = scopedToStaging ? SqlCapture.Restricted(Permission.EnvironmentView, new RoleScopeGrant(new HashSet<int>(), new HashSet<int>(), new HashSet<int> { ids["staging"] })) : null;

        await Run<IEnvironmentDataProvider, IResourceScopeContext>(async (provider, context) =>
        {
            var page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetEnvironmentPageAsync(spaceId, skip, take)).ConfigureAwait(false);

            page.Items.Select(e => e.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    [Fact]
    public async Task CanonicalPage_BreaksSortOrderTiesById()
    {
        await SeedAsync(("first", 1, 5), ("second", 1, 5));

        await Run<IEnvironmentDataProvider>(async provider =>
        {
            var ids = (await provider.GetEnvironmentPageAsync(1, 0, 30).ConfigureAwait(false)).Items.Select(e => e.Id).ToList();

            ids.ShouldBe(ids.OrderBy(id => id).ToList());
        });
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task GetByIdInSpace_FindsAnEnvironmentOnlyInItsOwnSpace(int spaceId, bool expectedFound)
    {
        var ids = await SeedAsync(("only-in-1", 1, 0));

        await Run<IEnvironmentDataProvider>(async provider => (await provider.GetEnvironmentByIdInSpaceAsync(ids["only-in-1"], spaceId).ConfigureAwait(false) != null).ShouldBe(expectedFound));
    }

    private async Task<Dictionary<string, int>> SeedAsync(params (string Name, int SpaceId, int SortOrder)[] environments)
    {
        var ids = new Dictionary<string, int>();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (name, spaceId, sortOrder) in environments)
            {
                var environment = new global::Squid.Core.Persistence.Entities.Deployments.Environment { Name = name, Slug = $"{name}-{Guid.NewGuid():N}", SpaceId = spaceId, SortOrder = sortOrder };

                await repository.InsertAsync(environment).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

                ids[name] = environment.Id;
            }
        });

        return ids;
    }
}
