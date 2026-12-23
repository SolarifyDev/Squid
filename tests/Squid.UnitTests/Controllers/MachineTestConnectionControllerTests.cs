using System.Reflection;
using Mediator.Net;
using Microsoft.AspNetCore.Mvc;
using Squid.Api.Controllers;
using Squid.Message.Commands.Machine;

namespace Squid.UnitTests.Controllers;

public class MachineTestConnectionControllerTests
{
    // The route names the target being edited; a machineId in the body must not be able to point the draft elsewhere.
    [Fact]
    public async Task EditDraft_TargetsTheMachineInTheRoute()
    {
        TestMachineConnectionDraftCommand sent = null;
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.SendAsync<TestMachineConnectionDraftCommand, TestMachineConnectionDraftResponse>(It.IsAny<TestMachineConnectionDraftCommand>(), It.IsAny<CancellationToken>())).Callback<TestMachineConnectionDraftCommand, CancellationToken>((c, _) => sent = c).ReturnsAsync(new TestMachineConnectionDraftResponse());

        await new MachineController(mediator.Object, null, null).TestMachineConnectionDraftAsync(42, new TestMachineConnectionDraftCommand { MachineId = 7, ClusterUrl = "https://kube.example" }, CancellationToken.None);

        sent.MachineId.ShouldBe(42);
        sent.ClusterUrl.ShouldBe("https://kube.example");
    }

    [Theory]
    [InlineData(nameof(MachineController.TestKubernetesApiConnectionAsync), "test-connection/kubernetes-api")]
    [InlineData(nameof(MachineController.TestMachineConnectionDraftAsync), "{machineId:int}/test-connection/draft")]
    [InlineData(nameof(MachineController.TestMachineConnectionAsync), "{machineId:int}/test-connection")]
    public void TestConnectionRoutes_ArePinned(string action, string template)
    {
        typeof(MachineController).GetMethod(action)!.GetCustomAttribute<HttpPostAttribute>()!.Template.ShouldBe(template);
    }
}
