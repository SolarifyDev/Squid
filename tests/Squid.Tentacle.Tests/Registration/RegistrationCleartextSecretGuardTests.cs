using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Squid.Message.Hardening;
using Squid.Tentacle.Abstractions;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Flavors.KubernetesAgent;
using Squid.Tentacle.Flavors.Tentacle;
using Squid.Tentacle.Registration;
using Squid.Tentacle.Tests.Support.Collections;

namespace Squid.Tentacle.Tests.Registration;

/// <summary>
/// S-07: Polling Tentacle and the Kubernetes agent attach ApiKey/Bearer to the registration request exactly like the Listening
/// Tentacle, so they must go through the same http+secret guard (one shared mechanism, same enforcement env var / modes).
/// Env var is process-global, so these share the collection of the other registration tests that hit a live listener.
/// </summary>
[Collection(TentacleProcessIntegrationCollection.Name)]
public sealed class RegistrationCleartextSecretGuardTests : IDisposable
{
    private readonly string _original = Environment.GetEnvironmentVariable(RegistrationSchemeGuard.EnforcementEnvVar);

    public void Dispose() => Environment.SetEnvironmentVariable(RegistrationSchemeGuard.EnforcementEnvVar, _original);

    private static void SetMode(string value) => Environment.SetEnvironmentVariable(RegistrationSchemeGuard.EnforcementEnvVar, value);

    private static TentacleSettings Settings(string url, string apiKey = "", string bearer = "tok") => new() { ServerUrl = url, ApiKey = apiKey, BearerToken = bearer };

    private static TentacleRegistrationClientOptions StubOptions(Action onRequest) => new()
    {
        MaxRetries = 1,
        InitialDelay = TimeSpan.Zero,
        MaxDelay = TimeSpan.Zero,
        DelayAsync = static (_, _) => Task.CompletedTask,
        HttpMessageHandlerFactory = () => new StubHandler(onRequest)
    };

    [Fact]
    public void SharedEnvVarName_IsTheListeningOne_AndPinned()
    {
        RegistrationSchemeGuard.EnforcementEnvVar.ShouldBe("SQUID_REGISTER_HTTPS_ENFORCEMENT");
        TentacleListeningRegistrar.EnforcementEnvVar.ShouldBe(RegistrationSchemeGuard.EnforcementEnvVar);
    }

    [Fact]
    public async Task Client_StrictMode_HttpWithSecret_RefusesBeforeAnyRequest()
    {
        SetMode("strict");
        var requests = 0;
        var client = new TentacleRegistrationClient(Settings("http://squid.example.com:7078"), "/p", new Dictionary<string, string>(), StubOptions(() => requests++));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => client.RegisterAsync("sub", "thumb", CancellationToken.None));

        ex.Message.ShouldContain("cleartext");
        requests.ShouldBe(0, "the credential must never be sent");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("warn")]
    [InlineData("off")]
    public async Task Client_DefaultWarnAndOff_HttpWithSecret_StillRegisters_NoBreakingChange(string mode)
    {
        SetMode(mode);
        var requests = 0;
        var client = new TentacleRegistrationClient(Settings("http://squid.example.com:7078", apiKey: "k"), "/p", new Dictionary<string, string>(), StubOptions(() => requests++));

        var result = await client.RegisterAsync("sub", "thumb", CancellationToken.None);

        result.MachineId.ShouldBe(7);
        requests.ShouldBe(1);
    }

    [Fact]
    public async Task Client_StrictMode_HttpWithoutSecret_StillRegisters()
    {
        SetMode("strict");
        var requests = 0;
        var client = new TentacleRegistrationClient(Settings("http://squid.example.com:7078", apiKey: "", bearer: ""), "/p", new Dictionary<string, string>(), StubOptions(() => requests++));

        await client.RegisterAsync("sub", "thumb", CancellationToken.None);

        requests.ShouldBe(1);
    }

    [Fact]
    public async Task Client_StrictMode_Https_StillRegisters()
    {
        SetMode("strict");
        var requests = 0;
        var client = new TentacleRegistrationClient(Settings("https://squid.example.com:7078"), "/p", new Dictionary<string, string>(), StubOptions(() => requests++));

        await client.RegisterAsync("sub", "thumb", CancellationToken.None);

        requests.ShouldBe(1);
    }

    // Seam tests: the real registrars (what the Polling Tentacle and the K8s agent entry points construct) must reach the guard.
    [Fact]
    public async Task PollingRegistrar_StrictMode_HttpWithSecret_IsRefused()
    {
        SetMode("strict");
        var registrar = new TentaclePollingRegistrar(Settings("http://127.0.0.1:1"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => registrar.RegisterAsync(new TentacleIdentity("sub", "thumb"), CancellationToken.None));

        ex.Message.ShouldContain("cleartext");
    }

    [Fact]
    public async Task ListeningRegistrar_StrictMode_HttpWithSecret_IsRefused()
    {
        SetMode("strict");
        var registrar = new TentacleListeningRegistrar(Settings("http://127.0.0.1:1"));

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => registrar.RegisterAsync(new TentacleIdentity("sub", "thumb"), CancellationToken.None));

        ex.Message.ShouldContain("cleartext");
    }

    [Fact]
    public async Task KubernetesAgentRegistrar_StrictMode_HttpWithSecret_IsRefused()
    {
        SetMode("strict");
        var registrar = new KubernetesAgentRegistrar(Settings("http://127.0.0.1:1"), new KubernetesSettings { Namespace = "ns" });

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => registrar.RegisterAsync(new TentacleIdentity("sub", "thumb"), CancellationToken.None));

        ex.Message.ShouldContain("cleartext");
    }

    [Theory]
    [InlineData(EnforcementMode.Off)]
    [InlineData(EnforcementMode.Warn)]
    [InlineData(EnforcementMode.Strict)]
    public void MalformedUrl_AlwaysThrows(EnforcementMode mode)
    {
        Should.Throw<InvalidOperationException>(() => RegistrationSchemeGuard.EnsureSchemeSafeForSecret("not a url", true, mode));
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Action _onRequest;

        public StubHandler(Action onRequest) => _onRequest = onRequest;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _onRequest();

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":{"machineId":7,"serverThumbprint":"T","subscriptionUri":"poll://sub/"}}""")
            });
        }
    }
}
