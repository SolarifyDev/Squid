using Mediator.Net;
using Microsoft.AspNetCore.Routing;
using Shouldly;
using Squid.Core.Services.Machines;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Machine;
using Squid.Message.Constants;
using Xunit;

namespace Squid.E2ETests.Logging;

/// <summary>
/// The HTTP routes stay disabled. Exercise the install commands through the real Mediator pipeline with seeded test keys
/// and capture the logs to verify that the script is redacted while other response fields remain visible.
/// </summary>
[Trait("Category", "E2E")]
public class InstallScriptLogRedactionE2ETests : IClassFixture<ApiHostE2EFixture<InstallScriptLogRedactionE2ETests>>, IAsyncLifetime
{
    private static readonly string TentacleKey = $"log-e2e-tentacle-bootstrap-{Guid.NewGuid():N}";
    private static readonly string KubernetesAgentKey = $"log-e2e-k8s-bootstrap-{Guid.NewGuid():N}";

    private readonly ApiHostE2EFixture<InstallScriptLogRedactionE2ETests> _fixture;
    private readonly CapturingLogSink _logs = new();

    public InstallScriptLogRedactionE2ETests(ApiHostE2EFixture<InstallScriptLogRedactionE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public Task InitializeAsync()
    {
        MultiplexCapturingSink.Instance.Register(_logs);

        return Task.CompletedTask;
    }

    public Task DisposeAsync()
    {
        MultiplexCapturingSink.Instance.Unregister(_logs);

        return Task.CompletedTask;
    }

    [Fact]
    public void BootstrapKeyInstallScriptRoutes_AreNotRegistered()
    {
        var routes = _fixture.ControllerEndpoints().OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText).ToArray();

        routes.ShouldNotContain("api/machines/generate-tentacle-install-script");
        routes.ShouldNotContain("api/machines/generate-kubernetes-agent-install-script");
    }

    [Fact]
    public async Task TentacleInstallScript_AnswersTheKey_ButNeverLogsIt()
    {
        await _fixture.AddApiKeyAsync(CurrentUsers.InternalUser.Id, TentacleKey, MachineScriptService.TentacleBootstrapKeyDescription);
        var command = new GenerateTentacleInstallScriptCommand { MachineName = $"log-e2e-{Guid.NewGuid():N}", ServerUrl = "https://squid.example", Environments = ["Dev"] };
        var answer = await _fixture.Run<IMediator, GenerateTentacleInstallScriptResponse>(mediator => mediator.SendAsync<GenerateTentacleInstallScriptCommand, GenerateTentacleInstallScriptResponse>(command));

        answer.Data.Scripts.ShouldContain(script => script.Content.Contains(TentacleKey));
        AssertLoggedWithoutKey("GenerateTentacleInstallScriptCommand", TentacleKey, "ServerThumbprint");
    }

    [Fact]
    public async Task KubernetesAgentInstallScript_AnswersTheKey_ButNeverLogsIt()
    {
        await _fixture.AddApiKeyAsync(CurrentUsers.InternalUser.Id, KubernetesAgentKey, MachineScriptService.KubernetesAgentBootstrapKeyDescription);
        var command = new GenerateKubernetesAgentInstallScriptCommand { AgentName = $"log-e2e-{Guid.NewGuid():N}", ServerUrl = "https://squid.example", Environments = ["Dev"] };
        var answer = await _fixture.Run<IMediator, GenerateKubernetesAgentInstallScriptResponse>(mediator => mediator.SendAsync<GenerateKubernetesAgentInstallScriptCommand, GenerateKubernetesAgentInstallScriptResponse>(command));

        answer.Data.AgentInstallScript.ShouldContain(KubernetesAgentKey, Case.Sensitive);
        AssertLoggedWithoutKey("GenerateKubernetesAgentInstallScriptCommand", KubernetesAgentKey, "SubscriptionId");
    }

    private void AssertLoggedWithoutKey(string messageName, string key, string keptField)
    {
        var handled = _logs.Messages.Where(m => m.Contains($"Message \"{messageName}\" handled", StringComparison.Ordinal)).ToList();

        handled.ShouldNotBeEmpty($"no '{messageName} handled' line was captured; check that LoggerSpecification is still in the Mediator pipeline (MediatorModule UseLogger)");
        handled.ShouldAllBe(m => m.Contains(keptField));
        _logs.Messages.Where(m => m.Contains(key, StringComparison.Ordinal)).ShouldBeEmpty("a captured log line holds the bootstrap key");
    }
}
