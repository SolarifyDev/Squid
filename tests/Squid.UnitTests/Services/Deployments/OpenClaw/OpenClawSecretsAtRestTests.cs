using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Chat;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Http;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Squid.Message.Commands.Chat;
using Squid.Message.Commands.Machine;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.UnitTests.Services.Deployments.OpenClaw;

/// <summary>
/// The OpenClaw inline gateway / hooks tokens are secrets inside the endpoint JSON: they are encrypted at rest by the one
/// <see cref="EndpointSecretFields"/> mechanism and decrypted at every read seam (deploy variables, health check, chat).
/// Read-both: a row saved before this change (plaintext) keeps working untouched.
/// </summary>
public sealed class OpenClawSecretsAtRestTests
{
    internal const string Envelope = VariableEncryptionService.EncryptionPrefixV3;

    internal static IAtRestSecretProtector RealProtector()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(key) }).Build();

        return new AtRestSecretProtector(new VariableEncryptionService(new SecuritySetting(config)));
    }

    private static OpenClawEndpointDto Endpoint(string gateway, string hooks) => new() { CommunicationStyle = "OpenClaw", BaseUrl = "https://oc.example", InlineGatewayToken = gateway, InlineHooksToken = hooks };

    // ── the mechanism ──────────────────────────────────────────────────────

    [Fact]
    public void Protect_EncryptsBothTokens_AndLeavesPlainFieldsAlone()
    {
        var endpoint = Endpoint("gw-secret", "hk-secret");

        EndpointSecretFields.Protect(endpoint, RealProtector());

        endpoint.InlineGatewayToken.ShouldStartWith(Envelope);
        endpoint.InlineHooksToken.ShouldStartWith(Envelope);
        endpoint.BaseUrl.ShouldBe("https://oc.example");
        endpoint.CommunicationStyle.ShouldBe("OpenClaw");
    }

    [Fact]
    public void Protect_IsIdempotent_NoDoubleWrap()
    {
        var protector = RealProtector();
        var endpoint = Endpoint("gw-secret", "hk-secret");

        EndpointSecretFields.Protect(endpoint, protector);
        var once = (endpoint.InlineGatewayToken, endpoint.InlineHooksToken);
        EndpointSecretFields.Protect(endpoint, protector);

        (endpoint.InlineGatewayToken, endpoint.InlineHooksToken).ShouldBe(once);
    }

    [Fact]
    public void Unprotect_RoundTrips_AndPassesLegacyPlaintextThrough()
    {
        var protector = RealProtector();
        var protectedEndpoint = Endpoint("gw-secret", "hk-secret");
        EndpointSecretFields.Protect(protectedEndpoint, protector);
        var legacy = Endpoint("legacy-gw", null);

        EndpointSecretFields.Unprotect(protectedEndpoint, protector);
        EndpointSecretFields.Unprotect(legacy, protector);

        protectedEndpoint.InlineGatewayToken.ShouldBe("gw-secret");
        protectedEndpoint.InlineHooksToken.ShouldBe("hk-secret");
        legacy.InlineGatewayToken.ShouldBe("legacy-gw");
        legacy.InlineHooksToken.ShouldBeNull();
    }

    // ── write seams ────────────────────────────────────────────────────────

    [Fact]
    public async Task Register_StoresTokensEncrypted_NotPlaintext()
    {
        var env = new MachineServiceHarness(RealProtector());

        await env.Registration.RegisterOpenClawAsync(new RegisterOpenClawCommand { MachineName = "oc", SpaceId = 1, BaseUrl = "https://oc.example", InlineGatewayToken = "gw-secret", InlineHooksToken = "hk-secret" }, CancellationToken.None);

        env.Added.Endpoint.ShouldNotContain("gw-secret");
        env.Added.Endpoint.ShouldNotContain("hk-secret");
        var stored = JsonSerializer.Deserialize<OpenClawEndpointDto>(env.Added.Endpoint);
        stored.InlineGatewayToken.ShouldStartWith(Envelope);
        (await env.Protector.UnprotectAsync(stored.InlineHooksToken, EndpointSecretFields.KdfScope)).ShouldBe("hk-secret");
    }

    [Fact]
    public async Task Update_LegacyPlaintextRow_UnrelatedEdit_ProtectsTokens()
    {
        var env = new MachineServiceHarness(RealProtector());
        var machine = env.SeedMachine(JsonSerializer.Serialize(Endpoint("legacy-gw", "legacy-hk")));

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, BaseUrl = "https://oc.example/v2" }, CancellationToken.None);

        var stored = JsonSerializer.Deserialize<OpenClawEndpointDto>(machine.Endpoint);
        stored.BaseUrl.ShouldBe("https://oc.example/v2");
        stored.InlineGatewayToken.ShouldStartWith(Envelope);
        (await env.Protector.UnprotectAsync(stored.InlineGatewayToken, EndpointSecretFields.KdfScope)).ShouldBe("legacy-gw");
        (await env.Protector.UnprotectAsync(stored.InlineHooksToken, EndpointSecretFields.KdfScope)).ShouldBe("legacy-hk");
    }

    [Fact]
    public async Task Update_AlreadyProtected_UnrelatedEdit_KeepsTokensByteIdentical()
    {
        var env = new MachineServiceHarness(RealProtector());
        var endpoint = Endpoint("gw", "hk");
        EndpointSecretFields.Protect(endpoint, env.Protector);
        var machine = env.SeedMachine(JsonSerializer.Serialize(endpoint));

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, BaseUrl = "https://oc.example/v2" }, CancellationToken.None);

        var stored = JsonSerializer.Deserialize<OpenClawEndpointDto>(machine.Endpoint);
        stored.InlineGatewayToken.ShouldBe(endpoint.InlineGatewayToken);
        stored.InlineHooksToken.ShouldBe(endpoint.InlineHooksToken);
    }

    [Fact]
    public async Task Update_NewToken_ReplacesOnlyThatToken_Encrypted()
    {
        var env = new MachineServiceHarness(RealProtector());
        var endpoint = Endpoint("gw", "hk");
        EndpointSecretFields.Protect(endpoint, env.Protector);
        var machine = env.SeedMachine(JsonSerializer.Serialize(endpoint));

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, InlineGatewayToken = "gw-new" }, CancellationToken.None);

        var stored = JsonSerializer.Deserialize<OpenClawEndpointDto>(machine.Endpoint);
        (await env.Protector.UnprotectAsync(stored.InlineGatewayToken, EndpointSecretFields.KdfScope)).ShouldBe("gw-new");
        stored.InlineHooksToken.ShouldBe(endpoint.InlineHooksToken);
        machine.Endpoint.ShouldNotContain("gw-new");
    }

    // ── read seams ─────────────────────────────────────────────────────────

    [Fact]
    public void Contributor_DecryptsProtectedTokens_AndPassesLegacyThrough()
    {
        var protector = RealProtector();
        var contributor = new OpenClawEndpointVariableContributor(protector);
        var protectedEndpoint = Endpoint("gw-secret", "hk-secret");
        EndpointSecretFields.Protect(protectedEndpoint, protector);

        var fromProtected = contributor.ContributeVariables(new EndpointContext { EndpointJson = JsonSerializer.Serialize(protectedEndpoint) });
        var fromLegacy = contributor.ContributeVariables(new EndpointContext { EndpointJson = JsonSerializer.Serialize(Endpoint("legacy-gw", "legacy-hk")) });

        fromProtected.First(v => v.Name == SpecialVariables.OpenClaw.GatewayToken).Value.ShouldBe("gw-secret");
        fromProtected.First(v => v.Name == SpecialVariables.OpenClaw.HooksToken).Value.ShouldBe("hk-secret");
        fromLegacy.First(v => v.Name == SpecialVariables.OpenClaw.GatewayToken).Value.ShouldBe("legacy-gw");
    }

    [Fact]
    public async Task HealthCheck_SendsTheDecryptedToken()
    {
        var protector = RealProtector();
        var endpoint = Endpoint("gw-secret", "hk");
        EndpointSecretFields.Protect(endpoint, protector);
        var factory = new Mock<ISquidHttpClientFactory>();
        string authorization = null;
        factory.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>()))
            .Callback<TimeSpan?, bool, Dictionary<string, string>>((_, _, headers) => authorization = headers["Authorization"])
            .Returns(() => new HttpClient(new StubHandler(HttpStatusCode.OK)));
        var strategy = new OpenClawHealthCheckStrategy(Mock.Of<IDeploymentAccountDataProvider>(), factory.Object, protector);

        var result = await strategy.CheckHealthAsync(new Machine { Endpoint = JsonSerializer.Serialize(endpoint) }, null, CancellationToken.None);

        result.Healthy.ShouldBeTrue();
        authorization.ShouldBe("Bearer gw-secret");
    }

    [Fact]
    public async Task Chat_SendsTheDecryptedToken()
    {
        var protector = RealProtector();
        var endpoint = Endpoint("gw-secret", "hk");
        EndpointSecretFields.Protect(endpoint, protector);
        var machines = new Mock<IMachineDataProvider>();
        machines.Setup(m => m.GetMachinesByFilterAsync(It.IsAny<HashSet<int>>(), It.IsAny<HashSet<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<Machine> { new() { Id = 1, Name = "oc", Endpoint = JsonSerializer.Serialize(endpoint) } });
        var factory = new Mock<ISquidHttpClientFactory>();
        string authorization = null;
        factory.Setup(f => f.PostAsJsonAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<bool>()))
            .Callback<string, object, CancellationToken, TimeSpan?, bool, Dictionary<string, string>, bool>((_, _, _, _, _, headers, _) => authorization = headers["Authorization"])
            .ReturnsAsync(new HttpResponseMessage(HttpStatusCode.InternalServerError) { Content = new StringContent("x") });
        var service = new OpenClawChatService(machines.Object, Mock.Of<IDeploymentAccountDataProvider>(), factory.Object, protector);

        await service.SendAsync(new SendOpenClawChatCommand { Messages = new() { new() { Role = "user", Content = "hi" } }, TimeoutSeconds = 5 }, CancellationToken.None);

        authorization.ShouldBe("Bearer gw-secret");
    }

    // ── API output ─────────────────────────────────────────────────────────

    [Fact]
    public async Task Api_GetListAndUpdate_NeverReturnTheTokens_ProtectedOrLegacy()
    {
        var env = new MachineServiceHarness(RealProtector());
        var protectedEndpoint = Endpoint("gw-secret", "hk-secret");
        EndpointSecretFields.Protect(protectedEndpoint, env.Protector);
        var protectedMachine = env.SeedMachine(JsonSerializer.Serialize(protectedEndpoint));
        var legacyMachine = env.SeedMachine(JsonSerializer.Serialize(Endpoint("legacy-gw", "legacy-hk")));

        var single = await env.Service.GetMachineAsync(new Squid.Message.Requests.Machines.GetMachineRequest { Id = legacyMachine.Id, SpaceId = 1 }, CancellationToken.None);
        var updated = await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = protectedMachine.Id, BaseUrl = "https://oc.example/v2" }, CancellationToken.None);

        foreach (var endpointJson in new[] { single.Data.Endpoint, updated.Data.Endpoint })
        {
            JsonSerializer.Deserialize<OpenClawEndpointDto>(endpointJson).InlineGatewayToken.ShouldBe(EndpointSecretFields.MaskedValue);
            JsonSerializer.Deserialize<OpenClawEndpointDto>(endpointJson).InlineHooksToken.ShouldBe(EndpointSecretFields.MaskedValue);
            endpointJson.ShouldNotContain("legacy-gw");
            endpointJson.ShouldNotContain(Envelope);
            endpointJson.ShouldContain("BaseUrl");
        }
    }

    [Fact]
    public async Task Api_LegacyGetMachinesAndListMachines_NeverReturnTheTokens()
    {
        var env = new MachineServiceHarness(RealProtector());
        var machine = env.SeedMachine(JsonSerializer.Serialize(Endpoint("legacy-gw", "legacy-hk")));
        env.Machines.Setup(m => m.GetMachinesAllSpacesPagingAsync(It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<CancellationToken>())).ReturnsAsync((1, new List<Machine> { machine }));
        env.Machines.Setup(m => m.GetMachinesInSpacePageAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Squid.Message.Response.PagedResult<Machine> { Items = new List<Machine> { machine }, TotalCount = 1 });

        var all = await env.Service.GetMachinesAsync(new Squid.Message.Requests.Machines.GetMachinesRequest(), CancellationToken.None);
        var listed = await env.Service.ListMachinesAsync(new Squid.Message.Requests.Machines.ListMachinesRequest { SpaceId = 1 }, CancellationToken.None);

        foreach (var endpointJson in new[] { all.Data.Machines.Single().Endpoint, listed.Data.Items.Single().Endpoint })
        {
            endpointJson.ShouldNotContain("legacy-");
            endpointJson.ShouldContain("BaseUrl");
        }
    }

    [Fact]
    public void Mask_ReplacesStoredSecretsCaseInsensitively_AndNestedOnes()
    {
        var json = """{"CommunicationStyle":"KubernetesApi","ClusterUrl":"https://k","Proxy":{"Host":"p","password":"proxy-secret"}}""";

        var masked = EndpointSecretFields.Mask(json, typeof(KubernetesApiEndpointDto));

        masked.ShouldNotContain("proxy-secret");
        masked.ShouldContain("\"password\":\"********\"");
        masked.ShouldContain("ClusterUrl");
        masked.ShouldContain("\"Host\":\"p\"");
    }

    [Fact]
    public void Mask_NoSecretPresent_ReturnsTheEndpointByteForByte()
    {
        var json = """{ "CommunicationStyle":"OpenClaw", "BaseUrl":"https://a?x=1&y=2" }""";

        EndpointSecretFields.Mask(json, typeof(OpenClawEndpointDto)).ShouldBe(json);
        EndpointSecretFields.Mask(json, null).ShouldBe(json);
    }

    [Fact]
    public void Mask_AnEmptyOrAbsentSecret_StaysEmptyOrAbsent_SoNotSetIsObservable()
    {
        var json = """{"CommunicationStyle":"OpenClaw","InlineGatewayToken":"","InlineHooksToken":null}""";

        EndpointSecretFields.Mask(json, typeof(OpenClawEndpointDto)).ShouldBe(json);
    }

    [Fact]
    public void Mask_UnparseableJson_NeverEchoesItBack()
    {
        EndpointSecretFields.Mask("{not json gw-secret", typeof(OpenClawEndpointDto)).ShouldBeNull();
    }

    // ── audit trail (#689 IsSecret) ────────────────────────────────────────

    [Fact]
    public void Audit_TokenChange_IsRecordedAsSecret_WithoutEitherValue()
    {
        var before = new Machine { Endpoint = JsonSerializer.Serialize(Endpoint("old-gw", "hk")) };
        var snapshot = MachineChanges.Capture(before);
        var after = new Machine { Endpoint = JsonSerializer.Serialize(Endpoint("new-gw", "hk")) };

        var change = MachineChanges.Describe(snapshot, after, Squid.Message.Enums.CommunicationStyle.OpenClaw).ShouldHaveSingleItem();

        change.Field.ShouldBe("Endpoint.InlineGatewayToken");
        change.IsSecret.ShouldBeTrue();
        change.OldValue.ShouldBeNull();
        change.NewValue.ShouldBeNull();
    }

    [Fact]
    public async Task Audit_UnrelatedEditOfProtectedRow_RecordsNoTokenChange()
    {
        var annotator = new Mock<Squid.Core.Services.Events.IDocumentChangeAnnotator>();
        var env = new MachineServiceHarness(RealProtector(), annotator.Object);
        var endpoint = Endpoint("gw", "hk");
        EndpointSecretFields.Protect(endpoint, env.Protector);
        var machine = env.SeedMachine(JsonSerializer.Serialize(endpoint));
        IReadOnlyList<Squid.Message.Models.Events.DocumentFieldChange> recorded = null;
        annotator.Setup(a => a.Annotate(It.IsAny<object>(), It.IsAny<IReadOnlyList<Squid.Message.Models.Events.DocumentFieldChange>>())).Callback<object, IReadOnlyList<Squid.Message.Models.Events.DocumentFieldChange>>((_, c) => recorded = c);

        await env.Service.UpdateMachineAsync(new UpdateMachineCommand { MachineId = machine.Id, BaseUrl = "https://oc.example/v2" }, CancellationToken.None);

        recorded.Select(c => c.Field).ShouldBe(new[] { "Endpoint.BaseUrl" });
    }

    private sealed class StubHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(status));
    }
}
