using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums;

namespace Squid.IntegrationTests.Services.Deployments.Process.Step;

/// <summary>
/// The deployment step list queries against real Postgres: the legacy paging query's SQL, captured from the unmodified data provider on main
/// and pinned here, so a canonical list built beside it can never change what the legacy list sends. Steps carry no scope column: the
/// process they are listed under is the resource the authorization pipeline checks.
/// </summary>
public class DeploymentStepDataProviderListTests : IntegrationTestBase<DeploymentStepDataProviderListTests>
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

    [Theory]
    [InlineData(1, 0, 30, new[] { "first", "second", "third" }, 3)]
    [InlineData(1, 1, 1, new[] { "second" }, 3)]
    [InlineData(2, 0, 30, new[] { "elsewhere" }, 1)]
    [InlineData(3, 0, 30, new string[0], 0)]
    [InlineData(4, 0, 30, new string[0], 0)]
    public async Task CanonicalPage_IsTheProcessesSteps_InStepOrder_AndCountedWholly(int processId, int skip, int take, string[] expectedNames, int expectedTotal)
    {
        await SeedAsync(("third", 1, 3), ("first", 1, 1), ("second", 1, 2), ("elsewhere", 2, 1), ("runbook", 3, 1));

        await Run<IDeploymentStepDataProvider>(async provider =>
        {
            var page = await provider.GetDeploymentStepPageAsync(processId, skip, take).ConfigureAwait(false);

            page.Items.Select(s => s.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        });
    }

    private async Task SeedAsync(params (string Name, int ProcessId, int StepOrder)[] steps)
    {
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(new DeploymentProcess { Id = 1, ProjectId = 1, SpaceId = 1 });
            await repository.InsertAsync(new DeploymentProcess { Id = 2, ProjectId = 2, SpaceId = 1 });
            await repository.InsertAsync(new DeploymentProcess { Id = 3, ProjectId = 1, SpaceId = 1, ProcessKind = DeploymentProcessKind.Runbook, OwnerId = 1 });
            await unitOfWork.SaveChangesAsync();

            foreach (var (name, processId, stepOrder) in steps)
            {
                await repository.InsertAsync(new DeploymentStep { Name = name, ProcessId = processId, StepOrder = stepOrder, StepType = "Action", Condition = "Success", StartTrigger = "StartAfterPrevious", PackageRequirement = "LetSquidDecide" }).ConfigureAwait(false);
                await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            }
        });
    }
}
