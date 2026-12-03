using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Deployments.Machine;
using Squid.UnitTests.Services.Deployments.OpenClaw;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// The Kubernetes API proxy password is a secret inside the endpoint JSON: encrypted at rest on both write paths (register, edit) by the
/// one <see cref="EndpointSecretFields"/> mechanism, decrypted where the script is built. Read-both: a row saved before this change (plaintext) keeps working.
/// </summary>
public sealed class KubernetesApiProxyPasswordAtRestTests
{
    private const string Envelope = OpenClawSecretsAtRestTests.Envelope;
    private const string Masked = EndpointSecretFields.MaskedValue;

    private static KubernetesApiEndpointProxyConfig Proxy(string password) => new() { Host = "proxy.corp", Port = "3128", Username = "u", Password = password };

    private static string Stored(string endpointJson) => JsonSerializer.Deserialize<KubernetesApiEndpointDto>(endpointJson).Proxy.Password;

    private static string StoredJson(string password) => JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://k", Proxy = Proxy(password) });

    // ── write: edit ────────────────────────────────────────────────────────

    [Fact]
    public void Merge_NewPassword_IsStoredProtected()
    {
        var protector = OpenClawSecretsAtRestTests.RealProtector();

        var merged = MachineService.MergeKubernetesApi(StoredJson(null), new UpdateMachineCommand { Proxy = Proxy("proxy-new") }, protector);

        Stored(merged).ShouldStartWith(Envelope);
        protector.Unprotect(Stored(merged), EndpointSecretFields.KdfScope).ShouldBe("proxy-new");
        merged.ShouldNotContain("proxy-new");
    }

    [Theory]
    [InlineData(Masked)]
    [InlineData("")]
    [InlineData(null)]
    public void Merge_EchoedOrBlankPassword_KeepsTheStoredEnvelopeByteForByte(string sent)
    {
        var protector = OpenClawSecretsAtRestTests.RealProtector();
        var storedEnvelope = protector.Protect("proxy-orig", EndpointSecretFields.KdfScope);

        var merged = MachineService.MergeKubernetesApi(StoredJson(storedEnvelope), new UpdateMachineCommand { Proxy = Proxy(sent) }, protector);

        Stored(merged).ShouldBe(storedEnvelope);
    }

    [Theory]
    [InlineData(Masked)]
    [InlineData("")]
    public void Merge_EchoedOrBlankPassword_OnALegacyPlaintextRow_KeepsTheValue_NowProtected(string sent)
    {
        var protector = OpenClawSecretsAtRestTests.RealProtector();

        var merged = MachineService.MergeKubernetesApi(StoredJson("legacy-plain"), new UpdateMachineCommand { Proxy = Proxy(sent) }, protector);

        protector.Unprotect(Stored(merged), EndpointSecretFields.KdfScope).ShouldBe("legacy-plain");
        Stored(merged).ShouldStartWith(Envelope);
    }

    [Fact]
    public void Merge_WithoutAProtector_StoresAsGiven_ForAConnectionTestDraft()
    {
        Stored(MachineService.MergeKubernetesApi(StoredJson("stored"), new UpdateMachineCommand { Proxy = Proxy("draft-new") })).ShouldBe("draft-new");
    }

    [Fact]
    public async Task UpdateMachine_ThroughTheService_ProtectsTheProxyPassword()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());
        var machine = env.SeedMachine(StoredJson("legacy-plain"));

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, Proxy = Proxy("proxy-new") }, CancellationToken.None);

        Stored(machine.Endpoint).ShouldStartWith(Envelope);
        env.Protector.Unprotect(Stored(machine.Endpoint), EndpointSecretFields.KdfScope).ShouldBe("proxy-new");
    }

    // ── write: register ────────────────────────────────────────────────────

    [Fact]
    public async Task RegisterKubernetesApi_ProtectsTheProxyPassword()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());

        await env.Registration.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand { MachineName = "k", SpaceId = 1, ClusterUrl = "https://k", Proxy = Proxy("proxy-reg") }, CancellationToken.None);

        Stored(env.Added.Endpoint).ShouldStartWith(Envelope);
        env.Added.Endpoint.ShouldNotContain("proxy-reg");
        env.Protector.Unprotect(Stored(env.Added.Endpoint), EndpointSecretFields.KdfScope).ShouldBe("proxy-reg");
    }

    // ── read: the script ───────────────────────────────────────────────────

    private static string Render(KubernetesApiContextScriptBuilder builder, string storedPassword)
    {
        var endpoint = new KubernetesApiEndpointDto { ClusterUrl = "https://k8s.example.com:6443", Namespace = "default", SkipTlsVerification = "False", UsePodServiceAccount = true, Proxy = Proxy(storedPassword) };

        return builder.WrapWithContext("echo hi", KubectlContextScriptHarness.Context(null, null, endpoint));
    }

    [Fact]
    public void Script_WithAProtector_BakesInThePlaintextPassword_NotTheEnvelope()
    {
        var protector = OpenClawSecretsAtRestTests.RealProtector();
        var envelope = protector.Protect("proxy-secret", EndpointSecretFields.KdfScope);

        var script = Render(new KubernetesApiContextScriptBuilder(protector), envelope);

        script.ShouldContain(ShellEscapeHelper.Base64Encode("proxy-secret"));
        script.ShouldNotContain(ShellEscapeHelper.Base64Encode(envelope));
    }

    [Fact]
    public void Script_WithAProtector_LegacyPlaintextRow_StillWorks()
    {
        var script = Render(new KubernetesApiContextScriptBuilder(OpenClawSecretsAtRestTests.RealProtector()), "legacy-plain");

        script.ShouldContain(ShellEscapeHelper.Base64Encode("legacy-plain"));
    }

    [Fact]
    public void Script_WithoutAProtector_PassesTheValueThrough()
    {
        Render(new KubernetesApiContextScriptBuilder(), "as-is").ShouldContain(ShellEscapeHelper.Base64Encode("as-is"));
    }

    // ── SSH goes through the same mechanism with the same scope ────────────

    [Fact]
    public void SshProxyPasswordScope_IsTheGenericEndpointScope()
    {
        SshEndpointDto.ProxyPasswordKdfScope.ShouldBe(EndpointSecretFields.KdfScope);
    }

    [Fact]
    public async Task RegisterSsh_ProtectsTheProxyPassword()
    {
        var env = new MachineServiceHarness(OpenClawSecretsAtRestTests.RealProtector());

        await env.Registration.RegisterSshAsync(new RegisterSshCommand { MachineName = "s", SpaceId = 1, Host = "h", Port = 22, ProxyPassword = "ssh-proxy" }, CancellationToken.None);

        var stored = JsonSerializer.Deserialize<SshEndpointDto>(env.Added.Endpoint).ProxyPassword;
        stored.ShouldStartWith(Envelope);
        env.Protector.Unprotect(stored, SshEndpointDto.ProxyPasswordKdfScope).ShouldBe("ssh-proxy");
    }
}
