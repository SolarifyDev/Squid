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
public class ProjectDataProviderListTests : IntegrationTestBase<ProjectDataProviderListTests>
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

    [Theory]
    [InlineData(1, null, 0, 30, false, new[] { "alpha", "beta", "gamma" }, 3)]
    [InlineData(1, null, 1, 1, false, new[] { "beta" }, 3)]
    [InlineData(1, "ta", 0, 30, false, new[] { "beta" }, 1)]
    [InlineData(2, null, 0, 30, false, new[] { "delta" }, 1)]
    [InlineData(3, null, 0, 30, false, new string[0], 0)]
    [InlineData(1, null, 0, 30, true, new[] { "beta" }, 1)]
    public async Task CanonicalPage_IsTheSpacesProjects_FilteredByKeywordAndRoleScope_OrderedByNameThenId_AndCountedWholly(int spaceId, string keyword, int skip, int take, bool scopedToBeta, string[] expectedNames, int expectedTotal)
    {
        var ids = await SeedAsync(("beta", 1), ("alpha", 1), ("gamma", 1), ("delta", 2));
        var frame = scopedToBeta ? SqlCapture.Restricted(Permission.ProjectView, new RoleScopeGrant(new HashSet<int> { ids["beta"] }, new HashSet<int>(), new HashSet<int>())) : null;

        await Run<IProjectDataProvider, IResourceScopeContext>(async (provider, context) =>
        {
            var page = await SqlCapture.InFrameAsync(context, frame, () => provider.GetProjectPageAsync(spaceId, keyword, skip, take)).ConfigureAwait(false);

            page.Items.Select(p => p.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    [Fact]
    public async Task CanonicalPage_BreaksNameTiesById()
    {
        await SeedAsync(("same", 1), ("same", 1));

        await Run<IProjectDataProvider>(async provider =>
        {
            var ids = (await provider.GetProjectPageAsync(1, null, 0, 30).ConfigureAwait(false)).Items.Select(p => p.Id).ToList();

            ids.ShouldBe(ids.OrderBy(id => id).ToList());
        });
    }

    private async Task<Dictionary<string, int>> SeedAsync(params (string Name, int SpaceId)[] projects)
    {
        var ids = new Dictionary<string, int>();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (name, spaceId) in projects)
            {
                var suffix = Guid.NewGuid().ToString("N")[..8];
                var group = new global::Squid.Core.Persistence.Entities.Deployments.ProjectGroup { Name = $"group-{suffix}", Slug = $"group-{suffix}", Description = string.Empty, SpaceId = spaceId };
                var lifecycle = new global::Squid.Core.Persistence.Entities.Deployments.Lifecycle { Name = $"lifecycle-{suffix}", Slug = $"lifecycle-{suffix}", SpaceId = spaceId };

                await repository.InsertAsync(group).ConfigureAwait(false);
                await repository.InsertAsync(lifecycle).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

                var project = new global::Squid.Core.Persistence.Entities.Deployments.Project { Name = name, Slug = $"{name}-{suffix}", ProjectGroupId = group.Id, LifecycleId = lifecycle.Id, Json = string.Empty, IncludedLibraryVariableSetIds = "[]", SpaceId = spaceId, LastModifiedDate = DateTimeOffset.UtcNow };

                await repository.InsertAsync(project).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

                ids[name] = project.Id;
            }
        });

        return ids;
    }
}
