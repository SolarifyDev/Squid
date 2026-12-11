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
public class ProjectGroupDataProviderListTests : IntegrationTestBase<ProjectGroupDataProviderListTests>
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

    [Theory]
    [InlineData(1, 0, 30, false, new[] { "alpha", "beta", "gamma" }, 3)]
    [InlineData(1, 1, 1, false, new[] { "beta" }, 3)]
    [InlineData(2, 0, 30, false, new[] { "delta" }, 1)]
    [InlineData(3, 0, 30, false, new string[0], 0)]
    [InlineData(1, 0, 30, true, new[] { "beta" }, 1)]
    public async Task CanonicalPage_IsTheSpacesGroups_FilteredByRoleScope_OrderedByNameThenId_AndCountedWholly(int spaceId, int skip, int take, bool scopedToBeta, string[] expectedNames, int expectedTotal)
    {
        var ids = await SeedAsync(("beta", 1), ("alpha", 1), ("gamma", 1), ("delta", 2));
        var frame = scopedToBeta ? SqlCapture.Restricted(Permission.ProjectView, new RoleScopeGrant(new HashSet<int>(), new HashSet<int> { ids["beta"] }, new HashSet<int>())) : null;

        await Run<IProjectGroupDataProvider, IResourceScopeContext>(async (provider, context) =>
        {
            var page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetProjectGroupPageAsync(spaceId, skip, take)).ConfigureAwait(false);

            page.Items.Select(g => g.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    [Fact]
    public async Task CanonicalPage_BreaksNameTiesById()
    {
        await SeedAsync(("same", 1), ("same", 1));

        await Run<IProjectGroupDataProvider>(async provider =>
        {
            var ids = (await provider.GetProjectGroupPageAsync(1, 0, 30).ConfigureAwait(false)).Items.Select(g => g.Id).ToList();

            ids.ShouldBe(ids.OrderBy(id => id).ToList());
        });
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task GetByIdInSpace_FindsAGroupOnlyInItsOwnSpace(int spaceId, bool expectedFound)
    {
        var ids = await SeedAsync(("only-in-1", 1));

        await Run<IProjectGroupDataProvider>(async provider => (await provider.GetByIdInSpaceAsync(ids["only-in-1"], spaceId).ConfigureAwait(false) != null).ShouldBe(expectedFound));
    }

    private async Task<Dictionary<string, int>> SeedAsync(params (string Name, int SpaceId)[] groups)
    {
        var ids = new Dictionary<string, int>();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (name, spaceId) in groups)
            {
                var group = new global::Squid.Core.Persistence.Entities.Deployments.ProjectGroup { Name = name, Slug = $"{name}-{Guid.NewGuid():N}", Description = string.Empty, SpaceId = spaceId };

                await repository.InsertAsync(group).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

                ids[name] = group.Id;
            }
        });

        return ids;
    }
}
