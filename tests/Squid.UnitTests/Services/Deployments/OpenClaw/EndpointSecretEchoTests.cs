using System.Text.Json;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Deployments.OpenClaw;

/// <summary>A client that echoes the masked value back (the shipped edit pages do) must never overwrite a secret with it, on any write path.</summary>
public sealed class EndpointSecretEchoTests
{
    private const string Masked = EndpointSecretFields.MaskedValue;

    [Fact]
    public void MaskedValue_IsPinned()
    {
        // Clients (SquidWeb) may compare against it; renaming it is a visible decision.
        Masked.ShouldBe("********");
    }

    // ── register: nothing is stored, so a masked value is no secret ────────

    [Fact]
    public async Task RegisterOpenClaw_MaskedTokens_AreNotStored()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());

        await env.Registration.RegisterOpenClawAsync(new RegisterOpenClawCommand { MachineName = "oc", SpaceId = 1, BaseUrl = "https://oc", InlineGatewayToken = Masked, InlineHooksToken = Masked }, CancellationToken.None);

        var stored = JsonSerializer.Deserialize<OpenClawEndpointDto>(env.Added.Endpoint);
        stored.InlineGatewayToken.ShouldBeNull();
        stored.InlineHooksToken.ShouldBeNull();
    }

    [Fact]
    public async Task RegisterSsh_MaskedProxyPassword_IsNotStored()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());

        await env.Registration.RegisterSshAsync(new RegisterSshCommand { MachineName = "s", SpaceId = 1, Host = "h", Port = 22, ProxyPassword = Masked }, CancellationToken.None);

        JsonSerializer.Deserialize<SshEndpointDto>(env.Added.Endpoint).ProxyPassword.ShouldBeNull();
    }

    [Fact]
    public void KubernetesApiDraftEndpoint_MaskedProxyPassword_IsNotCarried()
    {
        var draft = new RegisterKubernetesApiCommand { ClusterUrl = "https://k", Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "1", Password = Masked } };

        MachineRegistrationService.BuildKubernetesApiEndpoint(draft).Proxy.Password.ShouldBeNull();
    }

    // ── update / test-connection of a saved target: keep the stored value ──

    [Fact]
    public void KubernetesApiMerge_MaskedOrBlankProxyPassword_KeepsStored_NewReplaces()
    {
        var stored = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = "https://k", Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "1", Password = "orig" } });

        string Password(string sent) => JsonSerializer.Deserialize<KubernetesApiEndpointDto>(MachineService.MergeKubernetesApi(stored, new UpdateMachineCommand { Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Password = sent } })).Proxy.Password;

        Password(Masked).ShouldBe("orig");
        Password("").ShouldBe("orig");
        Password(null).ShouldBe("orig");
        Password("new").ShouldBe("new");
    }

    [Fact]
    public void KubernetesApiMerge_MaskedPasswordWithNoStoredProxy_StoresNothing()
    {
        var stored = JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = "https://k" });

        var merged = JsonSerializer.Deserialize<KubernetesApiEndpointDto>(MachineService.MergeKubernetesApi(stored, new UpdateMachineCommand { Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "1", Password = Masked } }));

        merged.Proxy.Password.ShouldBeNull();
    }

    [Fact]
    public async Task UpdateOpenClawAndSsh_MaskedValue_KeepsStored()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());
        var oc = new OpenClawEndpointDto { CommunicationStyle = "OpenClaw", BaseUrl = "https://oc", InlineGatewayToken = "gw", InlineHooksToken = "hk" };
        EndpointSecretFields.Protect(oc, env.Protector);
        var ssh = new SshEndpointDto { CommunicationStyle = "Ssh", Host = "h", Port = 22, ProxyPassword = env.Protector.Protect("pw", EndpointSecretFields.KdfScope) };
        var ocMachine = env.SeedMachine(JsonSerializer.Serialize(oc));
        var sshMachine = env.SeedMachine(JsonSerializer.Serialize(ssh));

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = ocMachine.Id, InlineGatewayToken = Masked, InlineHooksToken = Masked }, CancellationToken.None);
        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = sshMachine.Id, ProxyPassword = Masked }, CancellationToken.None);

        var ocAfter = JsonSerializer.Deserialize<OpenClawEndpointDto>(ocMachine.Endpoint);
        ocAfter.InlineGatewayToken.ShouldBe(oc.InlineGatewayToken);
        ocAfter.InlineHooksToken.ShouldBe(oc.InlineHooksToken);
        JsonSerializer.Deserialize<SshEndpointDto>(sshMachine.Endpoint).ProxyPassword.ShouldBe(ssh.ProxyPassword);
        ocMachine.Endpoint.ShouldNotContain(Masked);
        sshMachine.Endpoint.ShouldNotContain(Masked);
    }

    [Fact]
    public async Task UpdateOpenClawAndSsh_MaskedValueOnALegacyPlaintextRow_KeepsAndProtectsTheStoredValue()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());
        var machine = env.SeedMachine(JsonSerializer.Serialize(new OpenClawEndpointDto { CommunicationStyle = "OpenClaw", BaseUrl = "https://oc", InlineGatewayToken = "legacy-gw" }));

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, InlineGatewayToken = Masked }, CancellationToken.None);

        var stored = JsonSerializer.Deserialize<OpenClawEndpointDto>(machine.Endpoint);
        (await env.Protector.UnprotectAsync(stored.InlineGatewayToken, EndpointSecretFields.KdfScope)).ShouldBe("legacy-gw");
    }

    // ── the mechanism ──────────────────────────────────────────────────────

    [Fact]
    public void RestoreMasked_TakesStoredForMaskedOnly_AndNullWhenNothingStored()
    {
        var merged = new OpenClawEndpointDto { InlineGatewayToken = Masked, InlineHooksToken = "new" };

        EndpointSecretFields.RestoreMasked(merged, new OpenClawEndpointDto { InlineGatewayToken = "stored-gw", InlineHooksToken = "stored-hk" });

        merged.InlineGatewayToken.ShouldBe("stored-gw");
        merged.InlineHooksToken.ShouldBe("new");

        var fresh = new OpenClawEndpointDto { InlineGatewayToken = Masked };
        EndpointSecretFields.RestoreMasked(fresh, null);
        fresh.InlineGatewayToken.ShouldBeNull();
    }
}
