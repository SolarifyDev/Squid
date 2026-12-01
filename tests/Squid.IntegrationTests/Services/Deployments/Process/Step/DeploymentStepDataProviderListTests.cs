using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.Process.Step;

/// <summary>
/// The deployment step list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here, so a canonical list built beside it can never change what the legacy list sends. Steps carry no scope column: the
/// process they are listed under is the resource the authorization pipeline checks.
/// </summary>
public class DeploymentStepDataProviderListTests : TestBase
{
    public DeploymentStepDataProviderListTests() : base("DeploymentStepDataProviderList", "squid_it_step_list")
    {
    }

    [Fact]
    public async Task LegacyPagingQuery_SendsExactlyTheSqlMainSent()
    {
        const string expected = """
            SELECT count(*)::int
            FROM deployment_step AS d
            WHERE d.process_id = @__processId_0
            ---
            SELECT d.id, d.condition, d.created_by, d.created_date, d.is_disabled, d.is_required, d.last_modified_by, d.last_modified_date, d.name, d.package_requirement, d.process_id, d.start_trigger, d.step_order, d.step_type
            FROM deployment_step AS d
            WHERE d.process_id = @__processId_0
            ORDER BY d.step_order
            LIMIT @__p_1 OFFSET @__p_1
            """;

        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IDeploymentStepDataProvider>(provider => provider.GetDeploymentStepPagingAsync(7, 2, 10), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(expected);
    }
}
