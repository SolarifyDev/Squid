using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Machines;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Constants;
using Xunit;

namespace Squid.E2ETests.Logging;

/// <summary>
/// High fidelity: the production API host on a TestServer over a real, isolated Postgres database, logging through the production Mediator
/// pipeline into a capturing Serilog sink. Each install-script call answers the caller the script with the shared bootstrap key in it, exactly
/// as before, while the pipeline's log of that answer leaves the <c>[SecretField]</c> script out and keeps the rest.
/// </summary>
[Trait("Category", "E2E")]
public class InstallScriptLogRedactionE2ETests : IClassFixture<ApiHostE2EFixture<InstallScriptLogRedactionE2ETests>>, IAsyncLifetime
{
    private static readonly string TentacleKey = $"log-e2e-tentacle-bootstrap-{Guid.NewGuid():N}";
    private static readonly string KubernetesAgentKey = $"log-e2e-k8s-bootstrap-{Guid.NewGuid():N}";

    private static RoutingCaller _owner;

    private readonly ApiHostE2EFixture<InstallScriptLogRedactionE2ETests> _fixture;
    private readonly CapturingLogSink _logs = new();

    public InstallScriptLogRedactionE2ETests(ApiHostE2EFixture<InstallScriptLogRedactionE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        MultiplexCapturingSink.Instance.Register(_logs);

        _owner ??= await SeedAsync();
    }

    public Task DisposeAsync()
    {
        MultiplexCapturingSink.Instance.Unregister(_logs);

        return Task.CompletedTask;
    }

    [Fact]
    public async Task TentacleInstallScript_AnswersTheKey_ButNeverLogsIt()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/machines/generate-tentacle-install-script", new { machineName = $"log-e2e-{Guid.NewGuid():N}", serverUrl = "https://squid.example", environments = new[] { "Dev" } });

        AssertAnsweredWithKey(answer, TentacleKey);
        AssertLoggedWithoutKey("GenerateTentacleInstallScriptCommand", TentacleKey, "ServerThumbprint");
    }

    [Fact]
    public async Task KubernetesAgentInstallScript_AnswersTheKey_ButNeverLogsIt()
    {
        var answer = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, "/api/machines/generate-kubernetes-agent-install-script", new { agentName = $"log-e2e-{Guid.NewGuid():N}", serverUrl = "https://squid.example", environments = new[] { "Dev" } });

        AssertAnsweredWithKey(answer, KubernetesAgentKey);
        AssertLoggedWithoutKey("GenerateKubernetesAgentInstallScriptCommand", KubernetesAgentKey, "SubscriptionId");
    }

    private static void AssertAnsweredWithKey(RoutingAnswer answer, string key)
    {
        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Code.ShouldBe(200, answer.Raw);
        answer.Raw.ShouldContain(key, Case.Sensitive, "the caller must still receive the script with the bootstrap key in it");
    }

    private void AssertLoggedWithoutKey(string messageName, string key, string keptField)
    {
        var handled = _logs.Messages.Where(m => m.Contains($"Message \"{messageName}\" handled", StringComparison.Ordinal)).ToList();

        handled.ShouldNotBeEmpty($"no '{messageName} handled' line was captured; check that LoggerSpecification is still in the Mediator pipeline (MediatorModule UseLogger)");
        handled.ShouldAllBe(m => m.Contains(keptField));
        _logs.Messages.Where(m => m.Contains(key, StringComparison.Ordinal)).ShouldBeEmpty("a captured log line holds the bootstrap key");
    }

    private async Task<RoutingCaller> SeedAsync()
    {
        await _fixture.AddApiKeyAsync(CurrentUsers.InternalUser.Id, TentacleKey, MachineScriptService.TentacleBootstrapKeyDescription);
        await _fixture.AddApiKeyAsync(CurrentUsers.InternalUser.Id, KubernetesAgentKey, MachineScriptService.KubernetesAgentBootstrapKeyDescription);

        return await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
    }
}
