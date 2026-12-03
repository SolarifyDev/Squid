using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Interruption;
using Squid.Message.Requests.Deployments.Interruption;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.Deployments.Interruptions;

/// <summary>
/// The pending-interruption queries against real Postgres: the legacy query's SQL, captured from the unmodified service on main and pinned
/// here, so a canonical page built beside it can never change what the legacy list (and the deployment pipeline that shares it) sends; and
/// that canonical page: paging, count, oldest-first ordering, only the task's pending interruptions of the request space.
/// </summary>
public class DeploymentInterruptionListTests : IntegrationTestBase<DeploymentInterruptionListTests>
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

    [Theory]
    [InlineData(0, 2, new[] { 1, 2 })]
    [InlineData(2, 2, new[] { 3 })]
    [InlineData(3, 2, new int[0])]
    public async Task Page_IsOldestFirst_AndCountsEveryPendingInterruption(int skip, int take, int[] expectedOrdinals)
    {
        var ids = await SeedAsync(taskId: 7, spaceId: 1, count: 3);

        var page = await PageAsync(new ListTaskInterruptionsRequest { SpaceId = 1, TaskId = 7, Skip = skip, Take = take });

        page.TotalCount.ShouldBe(3);
        page.Items.Select(i => i.Id).ShouldBe(expectedOrdinals.Select(o => ids[o - 1]).ToList());
    }

    [Fact]
    public async Task Page_KeepsOnlyTheTasksPendingInterruptions_OfTheRequestSpace()
    {
        var own = await SeedAsync(taskId: 7, spaceId: 1, count: 1);
        await SeedAsync(taskId: 7, spaceId: 2, count: 1);
        await SeedAsync(taskId: 8, spaceId: 1, count: 1);
        await SeedAsync(taskId: 7, spaceId: 1, count: 1, resolution: "Proceed");

        var page = await PageAsync(new ListTaskInterruptionsRequest { SpaceId = 1, TaskId = 7, Take = 50 });

        page.Items.Select(i => i.Id).ShouldBe(own);
        page.Items.ShouldAllBe(i => i.IsPending);
        page.TotalCount.ShouldBe(1);
    }

    private Task<PagedResult<InterruptionDto>> PageAsync(ListTaskInterruptionsRequest request) => Run<IDeploymentInterruptionService, PagedResult<InterruptionDto>>(service => service.ListPendingInterruptionsAsync(request));

    private async Task<List<int>> SeedAsync(int taskId, int spaceId, int count, string resolution = null)
    {
        var interruptions = Enumerable.Range(1, count).Select(i => new DeploymentInterruption { ServerTaskId = taskId, DeploymentId = 1, InterruptionType = InterruptionType.ManualIntervention, StepDisplayOrder = i, StepName = $"step-{i}", ActionName = $"action-{i}", MachineName = string.Empty, SpaceId = spaceId, Resolution = resolution }).ToList();

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            foreach (var interruption in interruptions) await repository.InsertAsync(interruption);

            await unitOfWork.SaveChangesAsync();
        });

        return interruptions.Select(i => i.Id).ToList();
    }
}
