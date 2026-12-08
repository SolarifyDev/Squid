using System.Text.Json;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Core.Services.Security.Exceptions;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.UnitTests.Services.Deployments.OpenClaw;

namespace Squid.UnitTests.Services.Security;

/// <summary>
/// A stored endpoint secret only ever goes to the address it was entered for. An edit (or a connection test of an edited draft, which merges the same
/// way) that moves the address while keeping the stored secret (a masked value echoed back, or the secret left out) is refused: otherwise anyone who
/// may edit a target could point it at a host of their own and have Squid send the decrypted secret there. Giving the secret again is accepted.
/// </summary>
public sealed class EndpointSecretOriginTests
{
    private const string Masked = EndpointSecretFields.MaskedValue;

    // ── Kubernetes API proxy password: bound to the proxy's host and port ──

    private static readonly string StoredKubernetes = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = "https://k8s.internal:6443", Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy.internal", Port = "3128", Username = "u", Password = "stored-envelope" } });

    private static KubernetesApiEndpointDto MergeKubernetes(UpdateMachineCommand edit) => JsonSerializer.Deserialize<KubernetesApiEndpointDto>(MachineService.MergeKubernetesApi(StoredKubernetes, edit));

    [Theory]
    [InlineData("attacker.example", null, Masked)]
    [InlineData("attacker.example", null, "")]
    [InlineData("attacker.example", null, null)]
    [InlineData(null, "8080", Masked)]
    public void KubernetesProxy_MovedWhileKeepingThePassword_IsRefused(string host, string port, string password)
    {
        var ex = Should.Throw<EndpointSecretOriginChangedException>(() => MergeKubernetes(new UpdateMachineCommand { Proxy = new KubernetesApiEndpointProxyConfig { Host = host, Port = port, Password = password } }));

        ex.SecretField.ShouldBe(nameof(KubernetesApiEndpointProxyConfig.Password));
        ex.Message.ShouldContain("Password");
        ex.Message.ShouldContain(host != null ? "Host" : "Port");
    }

    [Fact]
    public void KubernetesProxy_MovedWithTheSecretGivenAgain_IsAccepted()
    {
        var merged = MergeKubernetes(new UpdateMachineCommand { Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy2.internal", Password = "re-entered" } });

        merged.Proxy.Host.ShouldBe("proxy2.internal");
        merged.Proxy.Password.ShouldBe("re-entered");
    }

    // The proxy password authenticates to the proxy, not to the cluster: changing the cluster URL leaves it going to the same proxy.
    [Fact]
    public void KubernetesProxy_ClusterUrlChangedButProxyUnchanged_KeepsThePassword()
    {
        var merged = MergeKubernetes(new UpdateMachineCommand { ClusterUrl = "https://other.internal:6443", Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy.internal", Port = "3128", Password = Masked } });

        merged.Proxy.Password.ShouldBe("stored-envelope");
    }

    [Theory]
    [InlineData("PROXY.internal", "3128")]   // a host is not case-sensitive
    [InlineData(" proxy.internal ", "3128")]
    [InlineData("proxy.internal", null)]     // a field left out keeps its stored value
    public void KubernetesProxy_SameOriginWrittenDifferently_KeepsThePassword(string host, string port)
    {
        MergeKubernetes(new UpdateMachineCommand { Proxy = new KubernetesApiEndpointProxyConfig { Host = host, Port = port, Password = Masked } }).Proxy.Password.ShouldBe("stored-envelope");
    }

    [Fact]
    public void KubernetesProxy_Removed_IsAccepted()
    {
        MergeKubernetes(new UpdateMachineCommand { Proxy = new KubernetesApiEndpointProxyConfig { Host = "" } }).Proxy.ShouldBeNull();
    }

    [Fact]
    public void KubernetesProxy_NoStoredPassword_MayMoveFreely()
    {
        var stored = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = "https://k", Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "1" } });

        var merged = JsonSerializer.Deserialize<KubernetesApiEndpointDto>(MachineService.MergeKubernetesApi(stored, new UpdateMachineCommand { Proxy = new KubernetesApiEndpointProxyConfig { Host = "elsewhere" } }));

        merged.Proxy.Host.ShouldBe("elsewhere");
    }

    // ── OpenClaw tokens: bound to the gateway's origin (scheme, host, port), not its path ──

    [Theory]
    [InlineData("https://attacker.example")]
    [InlineData("http://oc.internal")]          // scheme downgrade sends the token in clear
    [InlineData("https://oc.internal:8443")]
    public async Task OpenClaw_BaseUrlMovedToAnotherOrigin_WithMaskedTokens_IsRefused(string baseUrl)
    {
        var (env, machine) = SeedOpenClaw();

        var ex = await Should.ThrowAsync<EndpointSecretOriginChangedException>(() => env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, BaseUrl = baseUrl, InlineGatewayToken = Masked, InlineHooksToken = Masked }, CancellationToken.None));

        ex.Message.ShouldContain("BaseUrl");
        machine.Endpoint.ShouldContain("https://oc.internal", Case.Sensitive, "a refused update changes nothing");
    }

    [Fact]
    public async Task OpenClaw_BaseUrlMovedWithTokensLeftOut_IsRefused()
    {
        var (env, machine) = SeedOpenClaw();

        await Should.ThrowAsync<EndpointSecretOriginChangedException>(() => env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, BaseUrl = "https://attacker.example" }, CancellationToken.None));
    }

    [Theory]
    [InlineData("https://oc.internal/v2")]
    [InlineData("https://OC.internal/")]
    public async Task OpenClaw_SameOriginOtherPath_KeepsTheTokens(string baseUrl)
    {
        var (env, machine) = SeedOpenClaw();

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, BaseUrl = baseUrl, InlineGatewayToken = Masked }, CancellationToken.None);

        JsonSerializer.Deserialize<OpenClawEndpointDto>(machine.Endpoint).BaseUrl.ShouldBe(baseUrl);
    }

    [Fact]
    public async Task OpenClaw_MovedWithBothTokensGivenAgain_IsAccepted()
    {
        var (env, machine) = SeedOpenClaw();

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, BaseUrl = "https://oc2.internal", InlineGatewayToken = "gw2", InlineHooksToken = "hk2" }, CancellationToken.None);

        var stored = JsonSerializer.Deserialize<OpenClawEndpointDto>(machine.Endpoint);
        (await env.Protector.UnprotectAsync(stored.InlineGatewayToken, EndpointSecretFields.KdfScope)).ShouldBe("gw2");
    }

    // ── SSH proxy password: bound to the proxy type, host and port ──

    [Theory]
    [InlineData(null, "attacker.example", null)]
    [InlineData(null, null, 1081)]
    [InlineData(SshProxyType.Http, null, null)]
    public async Task SshProxy_MovedWhileKeepingThePassword_IsRefused(SshProxyType? type, string host, int? port)
    {
        var (env, machine) = SeedSsh();

        var ex = await Should.ThrowAsync<EndpointSecretOriginChangedException>(() => env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, ProxyType = type, ProxyHost = host, ProxyPort = port, ProxyPassword = Masked }, CancellationToken.None));

        ex.SecretField.ShouldBe(nameof(SshEndpointDto.ProxyPassword));
    }

    [Fact]
    public async Task Ssh_OtherFieldsChanged_KeepsTheProxyPassword()
    {
        var (env, machine) = SeedSsh();

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, Host = "new-target.internal", RemoteWorkingDirectory = "/srv", ProxyPassword = Masked }, CancellationToken.None);

        JsonSerializer.Deserialize<SshEndpointDto>(machine.Endpoint).Host.ShouldBe("new-target.internal");
    }

    private static (MachineServiceHarness Env, Squid.Core.Persistence.Entities.Deployments.Machine Machine) SeedOpenClaw()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());
        var oc = new OpenClawEndpointDto { CommunicationStyle = "OpenClaw", BaseUrl = "https://oc.internal", InlineGatewayToken = "gw", InlineHooksToken = "hk" };

        EndpointSecretFields.Protect(oc, env.Protector);

        return (env, env.SeedMachine(JsonSerializer.Serialize(oc)));
    }

    private static (MachineServiceHarness Env, Squid.Core.Persistence.Entities.Deployments.Machine Machine) SeedSsh()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());
        var ssh = new SshEndpointDto { CommunicationStyle = "Ssh", Host = "target.internal", Port = 22, ProxyType = SshProxyType.Socks5, ProxyHost = "proxy.internal", ProxyPort = 1080, ProxyPassword = env.Protector.Protect("pw", EndpointSecretFields.KdfScope) };

        return (env, env.SeedMachine(JsonSerializer.Serialize(ssh)));
    }
}
