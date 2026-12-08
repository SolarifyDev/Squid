using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.LifeCycle;

/// <summary>
/// The lifecycle list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here, so a canonical list built beside it can never change what the legacy list sends. Lifecycles are space-level: no role scope.
/// </summary>
public class LifeCycleDataProviderListTests : IntegrationTestBase<LifeCycleDataProviderListTests>
{
    public LifeCycleDataProviderListTests() : base("LifeCycleDataProviderList", "squid_it_lifecycle_list")
    {
    }

    [Fact]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent()
    {
        const string expected = """
            SELECT count(*)::int
            FROM (
                SELECT 1
                FROM lifecycle AS l
                INNER JOIN phase AS p ON l.id = p.lifecycle_id
                WHERE l.space_id = @__spaceId_Value_0
                GROUP BY l.id, l.created_by, l.created_date, l.last_modified_by, l.last_modified_date, l.name, l.release_retention_keep_forever, l.release_retention_quantity, l.release_retention_unit, l.slug, l.space_id, l.tentacle_retention_keep_forever, l.tentacle_retention_quantity, l.tentacle_retention_unit
            ) AS s
            ---
            SELECT s.id, s.created_by, s.created_date, s.last_modified_by, s.last_modified_date, s.name, s.release_retention_keep_forever, s.release_retention_quantity, s.release_retention_unit, s.slug, s.space_id, s.tentacle_retention_keep_forever, s.tentacle_retention_quantity, s.tentacle_retention_unit, s0.id, s0.created_by, s0.created_date, s0.is_optional_phase, s0.is_priority_phase, s0.last_modified_by, s0.last_modified_date, s0.lifecycle_id, s0.minimum_environments_before_promotion, s0.name, s0.release_retention_keep_forever, s0.release_retention_quantity, s0.release_retention_unit, s0.sort_order, s0.tentacle_retention_keep_forever, s0.tentacle_retention_quantity, s0.tentacle_retention_unit, s0.id0
            FROM (
                SELECT l.id, l.created_by, l.created_date, l.last_modified_by, l.last_modified_date, l.name, l.release_retention_keep_forever, l.release_retention_quantity, l.release_retention_unit, l.slug, l.space_id, l.tentacle_retention_keep_forever, l.tentacle_retention_quantity, l.tentacle_retention_unit
                FROM lifecycle AS l
                INNER JOIN phase AS p ON l.id = p.lifecycle_id
                WHERE l.space_id = @__spaceId_Value_0
                GROUP BY l.id, l.created_by, l.created_date, l.last_modified_by, l.last_modified_date, l.name, l.release_retention_keep_forever, l.release_retention_quantity, l.release_retention_unit, l.slug, l.space_id, l.tentacle_retention_keep_forever, l.tentacle_retention_quantity, l.tentacle_retention_unit
                LIMIT @__p_1 OFFSET @__p_1
            ) AS s
            LEFT JOIN (
                SELECT p0.id, p0.created_by, p0.created_date, p0.is_optional_phase, p0.is_priority_phase, p0.last_modified_by, p0.last_modified_date, p0.lifecycle_id, p0.minimum_environments_before_promotion, p0.name, p0.release_retention_keep_forever, p0.release_retention_quantity, p0.release_retention_unit, p0.sort_order, p0.tentacle_retention_keep_forever, p0.tentacle_retention_quantity, p0.tentacle_retention_unit, l0.id AS id0, l0.created_by AS created_by0, l0.created_date AS created_date0, l0.last_modified_by AS last_modified_by0, l0.last_modified_date AS last_modified_date0, l0.name AS name0, l0.release_retention_keep_forever AS release_retention_keep_forever0, l0.release_retention_quantity AS release_retention_quantity0, l0.release_retention_unit AS release_retention_unit0, l0.slug, l0.space_id, l0.tentacle_retention_keep_forever AS tentacle_retention_keep_forever0, l0.tentacle_retention_quantity AS tentacle_retention_quantity0, l0.tentacle_retention_unit AS tentacle_retention_unit0
                FROM lifecycle AS l0
                INNER JOIN phase AS p0 ON l0.id = p0.lifecycle_id
                WHERE l0.space_id = @__spaceId_Value_0
            ) AS s0 ON s.id = s0.id0 AND s.created_by = s0.created_by0 AND s.created_date = s0.created_date0 AND s.last_modified_by = s0.last_modified_by0 AND s.last_modified_date = s0.last_modified_date0 AND (s.name = s0.name0 OR (s.name IS NULL AND s0.name0 IS NULL)) AND s.release_retention_keep_forever = s0.release_retention_keep_forever0 AND s.release_retention_quantity = s0.release_retention_quantity0 AND s.release_retention_unit = s0.release_retention_unit0 AND (s.slug = s0.slug OR (s.slug IS NULL AND s0.slug IS NULL)) AND s.space_id = s0.space_id AND s.tentacle_retention_keep_forever = s0.tentacle_retention_keep_forever0 AND s.tentacle_retention_quantity = s0.tentacle_retention_quantity0 AND s.tentacle_retention_unit = s0.tentacle_retention_unit0
            ORDER BY s.id, s.created_by, s.created_date, s.last_modified_by, s.last_modified_date, s.name, s.release_retention_keep_forever, s.release_retention_quantity, s.release_retention_unit, s.slug, s.space_id, s.tentacle_retention_keep_forever, s.tentacle_retention_quantity, s.tentacle_retention_unit, s0.id0
            """;

        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<ILifeCycleDataProvider>(provider => provider.GetLifecyclePhasePagingAsync(1, 2, 10), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }

    [Theory]
    [InlineData(1, 0, 30, new[] { "first", "second" }, 2)]
    [InlineData(1, 1, 1, new[] { "second" }, 2)]
    [InlineData(2, 0, 30, new[] { "other" }, 1)]
    [InlineData(3, 0, 30, new string[0], 0)]
    public async Task CanonicalPage_IsTheSpacesLifecyclesWithPhases_OrderedById_AndCountedWholly(int spaceId, int skip, int take, string[] expectedNames, int expectedTotal)
    {
        await SeedAsync(("first", 1, 2), ("phaseless", 1, 0), ("second", 1, 1), ("other", 2, 1));

        await Run<ILifeCycleDataProvider>(async provider =>
        {
            var page = await provider.GetLifecyclePageAsync(spaceId, skip, take).ConfigureAwait(false);

            page.Items.Select(l => l.Lifecycle.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    [Fact]
    public async Task CanonicalPage_CarriesEachLifecyclesOwnPhases()
    {
        await SeedAsync(("first", 1, 2), ("second", 1, 1));

        await Run<ILifeCycleDataProvider>(async provider =>
        {
            var page = await provider.GetLifecyclePageAsync(1, 0, 30).ConfigureAwait(false);

            page.Items.Select(l => l.Phases.Count).ShouldBe([2, 1]);
            page.Items.SelectMany(l => l.Phases.Select(p => p.LifecycleId == l.Lifecycle.Id)).ShouldAllBe(own => own);
        });
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task GetByIdInSpace_FindsALifecycleOnlyInItsOwnSpace(int spaceId, bool expectedFound)
    {
        var ids = await SeedAsync(("only-in-1", 1, 0));

        await Run<ILifeCycleDataProvider>(async provider => (await provider.GetLifecycleByIdInSpaceAsync(ids["only-in-1"], spaceId, CancellationToken.None).ConfigureAwait(false) != null).ShouldBe(expectedFound));
    }

    private async Task<Dictionary<string, int>> SeedAsync(params (string Name, int SpaceId, int Phases)[] lifecycles)
    {
        var ids = new Dictionary<string, int>();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var (name, spaceId, phases) in lifecycles)
            {
                var lifecycle = new Lifecycle { Name = name, Slug = $"{name}-{Guid.NewGuid():N}", SpaceId = spaceId };

                await repository.InsertAsync(lifecycle).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

                for (var i = 1; i <= phases; i++) await repository.InsertAsync(new LifecyclePhase { LifecycleId = lifecycle.Id, Name = $"{name}-phase-{i}", SortOrder = i }).ConfigureAwait(false);

                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

                ids[name] = lifecycle.Id;
            }
        });

        return ids;
    }
}
