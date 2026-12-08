using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Machines;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Machine;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Environment names given by a registering agent, on REAL Postgres, for every registration that names environments by name (polling and
/// listening Tentacle, Kubernetes agent). World: "Production" in spaces 1 and 2, "Staging" only in space 2. A registration that names no
/// space (SpaceId 0: no header, no body value) binds every environment of those names, as it always has; one that names a space binds only
/// that space's. Re-registering updates the same machine.
/// </summary>
public class AgentRegistrationSpaceIntegrationTests : IntegrationTestBase<AgentRegistrationSpaceIntegrationTests>
{
    public enum Agent { Polling, Listening, KubernetesAgent }

    private sealed record World(int Production1, int Production2, int Staging2);

    public AgentRegistrationSpaceIntegrationTests() : base("AgentRegistrationSpace", "squid_it_agent_registration_space")
    {
    }

    [Theory]
    [InlineData(Agent.Polling)]
    [InlineData(Agent.Listening)]
    [InlineData(Agent.KubernetesAgent)]
    public async Task RegistrationNamingNoSpace_BindsTheNamedEnvironmentsAsBefore(Agent agent)
    {
        var w = await SeedAsync();

        var machineId = await RegisterAsync(agent, spaceId: 0);

        (await EnvironmentIdsOfAsync(machineId)).ShouldBe([w.Production1, w.Production2, w.Staging2], ignoreOrder: true);
    }

    [Theory]
    [InlineData(Agent.Polling)]
    [InlineData(Agent.Listening)]
    [InlineData(Agent.KubernetesAgent)]
    public async Task ReRegistrationNamingNoSpace_UpdatesTheSameMachine(Agent agent)
    {
        var w = await SeedAsync();
        var first = await RegisterAsync(agent, spaceId: 0, environments: "Production");

        var second = await RegisterAsync(agent, spaceId: 0, environments: "Production,Staging");

        second.ShouldBe(first);
        (await EnvironmentIdsOfAsync(second)).ShouldBe([w.Production1, w.Production2, w.Staging2], ignoreOrder: true);
    }

    [Theory]
    [InlineData(Agent.Polling, 1)]
    [InlineData(Agent.Polling, 2)]
    [InlineData(Agent.Listening, 2)]
    [InlineData(Agent.KubernetesAgent, 2)]
    public async Task RegistrationNamingASpace_BindsOnlyThatSpacesEnvironments(Agent agent, int spaceId)
    {
        var w = await SeedAsync();

        var machineId = await RegisterAsync(agent, spaceId);

        (await EnvironmentIdsOfAsync(machineId)).ShouldBe(spaceId == 1 ? [w.Production1] : [w.Production2, w.Staging2], ignoreOrder: true);
    }

    private async Task<int> RegisterAsync(Agent agent, int spaceId, string environments = "Production,Staging")
    {
        var response = await Run<IMachineRegistrationService, RegisterMachineResponseData>(service => agent switch
        {
            Agent.Polling => service.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand { MachineName = "polling-agent", Thumbprint = "AABBCC01", SubscriptionId = "subscription-polling", Roles = "web", Environments = environments, AgentVersion = "1.0.0", SpaceId = spaceId }),
            Agent.Listening => service.RegisterTentacleListeningAsync(new RegisterTentacleListeningCommand { MachineName = "listening-agent", Thumbprint = "AABBCC02", Uri = "https://listening-agent:10933/", Roles = "web", Environments = environments, AgentVersion = "1.0.0", SpaceId = spaceId }),
            _ => service.RegisterKubernetesAgentAsync(new RegisterKubernetesAgentCommand { MachineName = "kubernetes-agent", Thumbprint = "AABBCC03", SubscriptionId = "subscription-kubernetes", Roles = "k8s", Environments = environments, AgentVersion = "1.0.0", SpaceId = spaceId })
        });

        return response.MachineId;
    }

    private async Task<int[]> EnvironmentIdsOfAsync(int machineId)
    {
        var json = await Run<SquidDbContext, string>(async db => (await db.Set<Machine>().AsNoTracking().SingleAsync(m => m.Id == machineId)).EnvironmentIds);

        return JsonSerializer.Deserialize<int[]>(json);
    }

    private async Task<World> SeedAsync()
    {
        World world = null;

        await Run<IRepository, IUnitOfWork, SquidDbContext>(async (repository, unitOfWork, db) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var production1 = await builder.CreateEnvironmentAsync("Production");
            var production2 = await builder.CreateEnvironmentAsync("Production");
            var staging2 = await builder.CreateEnvironmentAsync("Staging");

            foreach (var environment in new[] { production2, staging2 }) db.Entry(environment).Property(nameof(DeploymentEnvironment.SpaceId)).CurrentValue = 2;

            await db.SaveChangesAsync();

            world = new World(production1.Id, production2.Id, staging2.Id);
        });

        return world;
    }
}
