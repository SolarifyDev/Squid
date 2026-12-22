using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Apps;

public class AppServerRulesTests
{
    internal static Machine Server(int id = 41, string style = "TentaclePolling") => new()
    {
        Id = id,
        Name = $"web-{id}",
        SpaceId = 3,
        Roles = DeploymentTargetFinder.SerializeRoles(["web"]),
        EnvironmentIds = DeploymentTargetFinder.SerializeIds([5]),
        HealthStatus = MachineHealthStatus.Healthy,
        Endpoint = $$"""{"CommunicationStyle":"{{style}}"}"""
    };

    [Theory]
    [InlineData("TentaclePolling", true)]
    [InlineData("TentacleListening", true)]
    [InlineData("Ssh", true)]
    [InlineData("KubernetesAgent", false)]
    [InlineData("KubernetesApi", false)]
    [InlineData("None", false)]
    public void OnlyASingleHost_IsAServer(string style, bool expected)
    {
        AppServerRules.IsServer(Server(style: style)).ShouldBe(expected);
        (AppServerRules.ProblemOf(Server(style: style)) == null).ShouldBe(expected);
    }

    [Theory]
    [InlineData(MachineHealthStatus.Healthy, null)]
    [InlineData(MachineHealthStatus.HasWarnings, null)]
    [InlineData(MachineHealthStatus.Unknown, null)]      // never checked: publishing finds out
    [InlineData(MachineHealthStatus.Unavailable, "cannot reach")]
    [InlineData(MachineHealthStatus.Unhealthy, "last check")]
    public void TheHealthOfAServer_DecidesWhetherItCanBeChosen(MachineHealthStatus health, string expected)
    {
        var server = Server();

        server.HealthStatus = health;

        ShouldSay(server, expected);
    }

    [Theory]
    [InlineData("""{"os":"Windows"}""", "Windows")]
    [InlineData("""{"os":"Linux"}""", null)]
    [InlineData("not json", null)]
    [InlineData(null, null)]
    public void AWindowsServer_IsNotOffered(string capabilities, string expected)
    {
        var server = Server();

        server.RuntimeCapabilitiesJson = capabilities;

        ShouldSay(server, expected);
    }

    [Fact]
    public void AServerThatIsOff_OrInNoEnvironment_OrWithoutATag_SaysSo()
    {
        var off = Server();
        var nowhere = Server();
        var untagged = Server();

        off.IsDisabled = true;
        nowhere.EnvironmentIds = "[]";
        untagged.Roles = "[]";

        ShouldSay(off, "turned off");
        ShouldSay(nowhere, "environment");
        ShouldSay(untagged, "target tag");
    }

    private static void ShouldSay(Machine server, string expected)
    {
        if (expected == null) AppServerRules.ProblemOf(server).ShouldBeNull();
        else AppServerRules.ProblemOf(server).ShouldContain(expected);
    }
}
