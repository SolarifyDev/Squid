using System.Linq;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;

namespace Squid.UnitTests.Services.Deployments.Execution;

/// <summary>A target's kind in the step catalog comes from its endpoint's communication style by name: every real transport has a kind, every target kind a transport.</summary>
public class TargetKindsTests
{
    [Fact]
    public void EveryRealCommunicationStyle_IsTheTargetKindOfTheSameName()
    {
        foreach (var style in Enum.GetValues<CommunicationStyle>().Where(s => s is not (CommunicationStyle.Unknown or CommunicationStyle.None)))
            TargetKinds.Of(style).ShouldBe(Enum.Parse<ActionTargetKind>(style.ToString()), style.ToString());
    }

    [Fact]
    public void EveryTargetKindButTheServer_IsAStyleATargetCanHave()
    {
        var kinds = Enum.GetValues<CommunicationStyle>().Select(TargetKinds.Of).OfType<ActionTargetKind>();

        kinds.ShouldBe(Enum.GetValues<ActionTargetKind>().Where(k => k != ActionTargetKind.Server), ignoreOrder: true);
    }

    [Theory]
    [InlineData(CommunicationStyle.Unknown)]
    [InlineData(CommunicationStyle.None)]
    [InlineData((CommunicationStyle)4242)]
    public void AStyleThatIsNoTransport_HasNoKind(CommunicationStyle style)
    {
        TargetKinds.Of(style).ShouldBeNull();
    }

    [Theory]
    [InlineData("""{"CommunicationStyle":"KubernetesAgent","SubscriptionId":"s"}""", ActionTargetKind.KubernetesAgent)]
    [InlineData("""{"communicationStyle":"ssh"}""", ActionTargetKind.Ssh)]
    public void AnEndpoint_IsReadForItsStyle(string endpoint, ActionTargetKind kind)
    {
        TargetKinds.Of(endpoint).ShouldBe(kind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("""{"CommunicationStyle":"Carrier pigeon"}""")]
    public void AnEndpointWithNoKnownStyle_HasNoKind(string endpoint)
    {
        TargetKinds.Of(endpoint).ShouldBeNull();
    }
}
