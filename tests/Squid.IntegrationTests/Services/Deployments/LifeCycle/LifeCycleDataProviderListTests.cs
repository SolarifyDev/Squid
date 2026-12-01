using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.LifeCycle;

/// <summary>
/// The lifecycle list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main and
/// pinned here, so a canonical list built beside it can never change what the legacy list sends. Lifecycles are space-level: no role scope.
/// </summary>
public class LifeCycleDataProviderListTests : TestBase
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
}
