using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Requests.Machines;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// The shipped edit flow at API level, on real Postgres: GET a machine (secrets masked), send the endpoint back as the
/// UI does (masked value echoed, blank, or a new value) and check the stored secret: echo and blank keep it (still
/// decrypting), a new value replaces it. For OpenClaw tokens, the SSH proxy password and the Kubernetes API proxy password.
/// </summary>
[Collection("EventsAudit")]
public class IntegrationEndpointSecretEcho : IntegrationTestBase<IntegrationEndpointSecretEcho>
{
    private const int SpaceId = 881;
    private const string Masked = EndpointSecretFields.MaskedValue;

    public IntegrationEndpointSecretEcho() : base("EndpointSecretEcho", "squid_it_endpoint_secret_echo")
    {
    }

    private async Task<int> SeedAsync(object endpoint)
    {
        var id = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var machine = new Machine { Name = $"m-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[1]", SpaceId = SpaceId, Endpoint = JsonSerializer.Serialize(endpoint), Slug = $"m-{Guid.NewGuid():N}" };
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            id = machine.Id;
        }).ConfigureAwait(false);

        return id;
    }

    private async Task<int> SeedAccountAsync() => await Run<IDeploymentAccountService, int>(async s => (await s.CreateAsync(new CreateDeploymentAccountCommand { SpaceId = SpaceId, Name = $"acc-{Guid.NewGuid():N}", AccountType = AccountType.Token, Credentials = JsonDocument.Parse("""{"token":"t"}""").RootElement }, CancellationToken.None)).DeploymentAccount.Id);

    private Task<UpdateMachineResponse> UpdateAsync(UpdateMachineCommand command)
    {
        command.SpaceId = SpaceId;

        return Run<IMachineService, UpdateMachineResponse>(s => s.UpdateMachineAsync(command, CancellationToken.None));
    }

    private Task<string> ApiEndpointAsync(int id) => Run<IMachineService, string>(async s => (await s.GetMachineAsync(new GetMachineRequest { Id = id, SpaceId = SpaceId }, CancellationToken.None)).Data.Endpoint);

    private Task<string> RawEndpointAsync(int id) => Run<IRepository, string>(r => r.QueryNoTracking<Machine>(m => m.Id == id).Select(m => m.Endpoint).SingleAsync());

    private Task<string> PlainAsync(string stored) => Run<IAtRestSecretProtector, string>(p => p.UnprotectAsync(stored, EndpointSecretFields.KdfScope));

    // ── OpenClaw ───────────────────────────────────────────────────────────

    [Fact]
    public async Task OpenClaw_TheEditFlow_KeepsOnEchoAndOnOmit_ReplacesOnNewValue()
    {
        var id = await SeedAsync(new OpenClawEndpointDto { CommunicationStyle = "OpenClaw", BaseUrl = "https://oc.example", InlineGatewayToken = "gw-orig", InlineHooksToken = "hk-orig" });
        await UpdateAsync(new UpdateMachineCommand { MachineId = id, BaseUrl = "https://oc.example/v2" });
        var protectedBefore = JsonSerializer.Deserialize<OpenClawEndpointDto>(await RawEndpointAsync(id));
        var api = JsonSerializer.Deserialize<OpenClawEndpointDto>(await ApiEndpointAsync(id));

        api.InlineGatewayToken.ShouldBe(Masked);
        api.InlineHooksToken.ShouldBe(Masked);

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, InlineGatewayToken = api.InlineGatewayToken, InlineHooksToken = api.InlineHooksToken });
        await UpdateAsync(new UpdateMachineCommand { MachineId = id, BaseUrl = "https://oc.example/v3" });

        var kept = JsonSerializer.Deserialize<OpenClawEndpointDto>(await RawEndpointAsync(id));
        kept.InlineGatewayToken.ShouldBe(protectedBefore.InlineGatewayToken);
        kept.InlineHooksToken.ShouldBe(protectedBefore.InlineHooksToken);
        (await PlainAsync(kept.InlineGatewayToken)).ShouldBe("gw-orig");

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, InlineGatewayToken = "gw-new" });

        var replaced = JsonSerializer.Deserialize<OpenClawEndpointDto>(await RawEndpointAsync(id));
        (await PlainAsync(replaced.InlineGatewayToken)).ShouldBe("gw-new");
        replaced.InlineHooksToken.ShouldBe(protectedBefore.InlineHooksToken);
    }

    // ── SSH ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Ssh_TheEditFlow_KeepsOnEchoAndOnOmit_ReplacesOnNewValue()
    {
        var id = await SeedAsync(new SshEndpointDto { CommunicationStyle = "Ssh", Host = "h", Port = 22, ProxyHost = "p", ProxyPort = 8080, ProxyPassword = "proxy-orig" });
        await UpdateAsync(new UpdateMachineCommand { MachineId = id, Host = "h2" });
        var protectedBefore = JsonSerializer.Deserialize<SshEndpointDto>(await RawEndpointAsync(id)).ProxyPassword;

        JsonSerializer.Deserialize<SshEndpointDto>(await ApiEndpointAsync(id)).ProxyPassword.ShouldBe(Masked);

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, ProxyPassword = Masked });
        await UpdateAsync(new UpdateMachineCommand { MachineId = id, Host = "h3" });

        var kept = JsonSerializer.Deserialize<SshEndpointDto>(await RawEndpointAsync(id)).ProxyPassword;
        kept.ShouldBe(protectedBefore);
        (await PlainAsync(kept)).ShouldBe("proxy-orig");

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, ProxyPassword = "proxy-new" });

        (await PlainAsync(JsonSerializer.Deserialize<SshEndpointDto>(await RawEndpointAsync(id)).ProxyPassword)).ShouldBe("proxy-new");
    }

    // ── Kubernetes API ─────────────────────────────────────────────────────

    [Fact]
    public async Task KubernetesApi_TheEditFlow_KeepsOnEchoAndOnBlank_ReplacesOnNewValue()
    {
        var accountId = await SeedAccountAsync();
        var id = await SeedAsync(new KubernetesApiEndpointDto
        {
            CommunicationStyle = "KubernetesApi", ClusterUrl = "https://kube.example:6443", SkipTlsVerification = "False", ProviderConfig = "{}",
            Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Username = "u", Password = "proxy-orig" },
            ResourceReferences = new() { new EndpointResourceReference { Type = EndpointResourceType.AuthenticationAccount, ResourceId = accountId } }
        });
        var api = JsonSerializer.Deserialize<KubernetesApiEndpointDto>(await ApiEndpointAsync(id));

        api.Proxy.Password.ShouldBe(Masked, customMessage: "the edit page derives \"password set\" from a non-empty value here.");

        // The UI echoes the proxy back with the masked password, or sends it blank.
        await UpdateAsync(new UpdateMachineCommand { MachineId = id, Proxy = new KubernetesApiEndpointProxyConfig { Host = api.Proxy.Host, Port = api.Proxy.Port, Username = api.Proxy.Username, Password = api.Proxy.Password } });
        (await Plain(id)).ShouldBe("proxy-orig");

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, Proxy = new KubernetesApiEndpointProxyConfig { Host = api.Proxy.Host, Port = api.Proxy.Port, Username = api.Proxy.Username, Password = "" } });
        (await Plain(id)).ShouldBe("proxy-orig");

        await UpdateAsync(new UpdateMachineCommand { MachineId = id, Proxy = new KubernetesApiEndpointProxyConfig { Host = api.Proxy.Host, Port = api.Proxy.Port, Username = api.Proxy.Username, Password = "proxy-new" } });
        (await Plain(id)).ShouldBe("proxy-new");
    }

    private async Task<string> Stored(int id) => JsonSerializer.Deserialize<KubernetesApiEndpointDto>(await RawEndpointAsync(id)).Proxy.Password;

    private async Task<string> Plain(int id) => await PlainAsync(await Stored(id));

    // The container must pick the constructor that takes the protector, or the envelope reaches the script undecrypted.
    [Fact]
    public async Task KubernetesApi_TheContainerBuiltScriptBuilder_DecryptsTheProxyPassword()
    {
        var envelope = await Run<IAtRestSecretProtector, string>(p => Task.FromResult(p.Protect("proxy-di", EndpointSecretFields.KdfScope)));
        var endpoint = new KubernetesApiEndpointDto { ClusterUrl = "https://k:6443", UsePodServiceAccount = true, Proxy = new KubernetesApiEndpointProxyConfig { Host = "p", Port = "1", Password = envelope } };
        var context = new Squid.Core.Services.DeploymentExecution.Transport.ScriptContext { Endpoint = new Squid.Core.Services.DeploymentExecution.Transport.EndpointContext { TargetName = "t", EndpointJson = JsonSerializer.Serialize(endpoint) } };

        var script = await Run<Squid.Core.Services.DeploymentExecution.Kubernetes.IKubernetesApiContextScriptBuilder, string>(b => Task.FromResult(b.WrapWithContext("echo", context)));

        script.ShouldContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("proxy-di")));
        script.ShouldNotContain(Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(envelope)));
    }

    [Fact]
    public async Task KubernetesApi_ALegacyPlaintextRow_IsReadableAndBecomesProtectedOnTheFirstSave_NewRowsAreProtected()
    {
        var accountId = await SeedAccountAsync();
        var legacy = await SeedAsync(new KubernetesApiEndpointDto
        {
            CommunicationStyle = "KubernetesApi", ClusterUrl = "https://kube.example:6443", SkipTlsVerification = "False", ProviderConfig = "{}",
            Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Password = "legacy-plain" },
            ResourceReferences = new() { new EndpointResourceReference { Type = EndpointResourceType.AuthenticationAccount, ResourceId = accountId } }
        });

        (await Stored(legacy)).ShouldBe("legacy-plain");
        JsonSerializer.Deserialize<KubernetesApiEndpointDto>(await ApiEndpointAsync(legacy)).Proxy.Password.ShouldBe(Masked);

        await UpdateAsync(new UpdateMachineCommand { MachineId = legacy, Namespace = "apps" });

        (await Stored(legacy)).ShouldStartWith("SQUID_ENCRYPTED_V3:");
        (await Plain(legacy)).ShouldBe("legacy-plain");
    }
}
