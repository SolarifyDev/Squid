using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Deployments.Interruptions;

/// <summary>
/// The pending-interruption queries against real Postgres: the legacy query's SQL, captured from the unmodified service on main and pinned
/// here, so a canonical page built beside it can never change what the legacy list (and the deployment pipeline that shares it) sends.
/// </summary>
public class DeploymentInterruptionListTests : TestBase
{
    private const string LegacySql = """
        SELECT d.id, d.action_name, d.administrator_override_user_id, d.administrator_override_user_name, d.created_by, d.created_date, d.deployment_id, d.error_message, d.form_json, d.interruption_type, d.last_modified_by, d.last_modified_date, d.machine_name, d.resolution, d.resolved_at, d.responsible_team_ids, d.responsible_user_id, d.server_task_id, d.space_id, d.step_display_order, d.step_name, d.submitted_values_json
        FROM deployment_interruption AS d
        WHERE d.server_task_id = @__serverTaskId_0 AND d.resolution IS NULL
        """;

    public DeploymentInterruptionListTests() : base("DeploymentInterruptionList", "squid_it_interruption_list")
    {
    }

    [Fact]
    public async Task LegacyPendingQuery_SendsExactlyTheSqlMainSent()
    {
        var capture = new SqlCapture();
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

        await Run<IDeploymentInterruptionService>(service => service.GetPendingInterruptionsAsync(7), capture.Registration(connectionString));

        string.Join("\n---\n", capture.Commands).ShouldBe(LegacySql);
    }
}
