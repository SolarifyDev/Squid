using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Halibut;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Contracts.Tentacle;

namespace Squid.UnitTests.Services.Machines.HealthCheck;

/// <summary>
/// Who has the agent itself answer, and who makes do with its answer of up to a minute ago: Halibut keeps an answer under what the request enumerates, so a request that enumerates nothing may be answered without a call.
/// </summary>
public sealed class HealthCheckAsksTheAgentTests
{
    private readonly Mock<IHalibutClientFactory> _factory = new();
    private CapabilitiesRequest _asked;

    public HealthCheckAsksTheAgentTests()
    {
        var client = new Mock<IAsyncCapabilitiesService>();
        client.Setup(c => c.GetCapabilitiesAsync(It.IsAny<CapabilitiesRequest>())).Callback<CapabilitiesRequest>(r => _asked = r).ReturnsAsync(new CapabilitiesResponse());
        _factory.Setup(f => f.CreateCapabilitiesClient(It.IsAny<ServiceEndPoint>())).Returns(client.Object);
    }

    [Theory]
    [InlineData("TentaclePolling", false)]
    [InlineData("TentaclePolling", true)]
    [InlineData("KubernetesAgent", false)]
    [InlineData("KubernetesAgent", true)]
    public async Task ACheck_AsksTheAgentItself_OnlyWhenToldTo(string style, bool askAgent)
    {
        IHealthCheckStrategy strategy = style == "KubernetesAgent" ? new KubernetesAgentHealthCheckStrategy(_factory.Object) : new TentacleHealthCheckStrategy(_factory.Object);
        var machine = new Machine { Endpoint = $$"""{"CommunicationStyle":"{{style}}","SubscriptionId":"sub","Thumbprint":"AABB"}""" };

        await strategy.CheckHealthAsync(machine, null, CancellationToken.None, askAgent: askAgent);

        _asked.Any().ShouldBe(askAgent);
    }

    [Fact]
    public async Task TheLivenessProbe_AlwaysAsksTheAgentItself()
    {
        await new HalibutLivenessProbe(_factory.Object).ProbeAsync(new ServiceEndPoint("https://localhost:1/", "AABB", null), TimeSpan.FromSeconds(5), CancellationToken.None);

        _asked.Any().ShouldBeTrue();
    }
}
