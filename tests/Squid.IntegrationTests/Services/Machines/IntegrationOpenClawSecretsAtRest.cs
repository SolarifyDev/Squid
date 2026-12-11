using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Machine;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Requests.Machines;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Real Postgres + real DI + real AES-256-GCM: OpenClaw inline tokens are stored as envelopes in the endpoint jsonb, the
/// DI-resolved contributor decrypts them, a row saved before the change (plaintext) keeps working and is protected on its next
/// save, the API never returns a token, and concurrent readers/writers of one row never see a half-protected value.
/// </summary>
public class IntegrationOpenClawSecretsAtRest : IntegrationTestBase<IntegrationOpenClawSecretsAtRest>
{
    private const string Envelope = "SQUID_ENCRYPTED_V3:";

    public IntegrationOpenClawSecretsAtRest() : base("OpenClawSecretsAtRest", "squid_it_openclaw_secrets_atrest")
    {
    }

    private static string EndpointJson(string gateway, string hooks) => JsonSerializer.Serialize(new OpenClawEndpointDto { CommunicationStyle = "OpenClaw", BaseUrl = "https://oc.example", InlineGatewayToken = gateway, InlineHooksToken = hooks });

    private async Task<int> SeedAsync(string endpointJson)
    {
        var id = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var machine = new Machine { Name = $"oc-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]", SpaceId = 1, Endpoint = endpointJson, Slug = $"oc-{Guid.NewGuid():N}" };
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
            id = machine.Id;
        }).ConfigureAwait(false);

        return id;
    }

    private Task<string> RawEndpointAsync(int id) => Run<IRepository, string>(r => r.QueryNoTracking<Machine>(m => m.Id == id).Select(m => m.Endpoint).SingleAsync());

    private async Task<(string Gateway, string Hooks)> ContributedTokensAsync(int id)
    {
        var tokens = (Gateway: (string)null, Hooks: (string)null);

        await Run<IMachineDataProvider, IEnumerable<IEndpointVariableContributor>>(async (machines, contributors) =>
        {
            var machine = await machines.GetMachinesByIdAsync(id, CancellationToken.None).ConfigureAwait(false);
            var vars = contributors.OfType<OpenClawEndpointVariableContributor>().Single().ContributeVariables(new EndpointContext { EndpointJson = machine.Endpoint });

            tokens = (vars.First(v => v.Name == SpecialVariables.OpenClaw.GatewayToken).Value, vars.First(v => v.Name == SpecialVariables.OpenClaw.HooksToken).Value);
        }).ConfigureAwait(false);

        return tokens;
    }

    private Task UpdateAsync(int id, string baseUrl) => Run<IMachineService>(s => s.UpdateMachineAsync(new UpdateMachineCommand { SpaceId = 1, MachineId = id, BaseUrl = baseUrl }, CancellationToken.None));

    [Fact]
    public async Task Register_StoresEnvelopes_AndTheDiContributorDecryptsThem()
    {
        var response = await Run<IMachineRegistrationService, RegisterMachineResponseData>(s => s.RegisterOpenClawAsync(new RegisterOpenClawCommand { SpaceId = 1, MachineName = $"oc-{Guid.NewGuid():N}", BaseUrl = "https://oc.example", InlineGatewayToken = "gw-secret-7731", InlineHooksToken = "hk-secret-7731" }, CancellationToken.None));

        var raw = await RawEndpointAsync(response.MachineId);

        raw.ShouldContain(Envelope);
        raw.ShouldNotContain("gw-secret-7731");
        raw.ShouldNotContain("hk-secret-7731");
        (await ContributedTokensAsync(response.MachineId)).ShouldBe(("gw-secret-7731", "hk-secret-7731"), customMessage: "proves the protector is wired into the DI-resolved contributor, not a silent no-op.");
    }

    [Fact]
    public async Task LegacyPlaintextRow_ReadsVerbatim_ThenIsProtectedOnItsNextSave()
    {
        var id = await SeedAsync(EndpointJson("legacy-gw", "legacy-hk"));

        (await ContributedTokensAsync(id)).ShouldBe(("legacy-gw", "legacy-hk"));
        (await RawEndpointAsync(id)).ShouldContain("legacy-gw", customMessage: "a read must not rewrite the row.");

        await UpdateAsync(id, "https://oc.example/moved");

        var raw = await RawEndpointAsync(id);
        raw.ShouldNotContain("legacy-gw");
        raw.ShouldNotContain("legacy-hk");
        raw.ShouldContain("oc.example/moved");
        (await ContributedTokensAsync(id)).ShouldBe(("legacy-gw", "legacy-hk"));
    }

    [Fact]
    public async Task ReSave_OfAProtectedRow_KeepsTheEnvelopeByteIdentical()
    {
        var id = await SeedAsync(EndpointJson("gw", "hk"));
        await UpdateAsync(id, "https://oc.example/one");
        var first = JsonSerializer.Deserialize<OpenClawEndpointDto>(await RawEndpointAsync(id));

        await UpdateAsync(id, "https://oc.example/two");

        var second = JsonSerializer.Deserialize<OpenClawEndpointDto>(await RawEndpointAsync(id));
        second.InlineGatewayToken.ShouldBe(first.InlineGatewayToken);
        second.InlineHooksToken.ShouldBe(first.InlineHooksToken);
    }

    [Fact]
    public async Task Api_GetMachine_NeverReturnsTheTokens()
    {
        var protectedId = await SeedAsync(EndpointJson("gw-secret-9", "hk-secret-9"));
        await UpdateAsync(protectedId, "https://oc.example/protected");
        var legacyId = await SeedAsync(EndpointJson("legacy-gw-9", "legacy-hk-9"));

        foreach (var id in new[] { protectedId, legacyId })
        {
            var dto = (await Run<IMachineService, GetMachineResponse>(s => s.GetMachineAsync(new GetMachineRequest { Id = id, SpaceId = 1 }, CancellationToken.None))).Data;

            JsonSerializer.Deserialize<OpenClawEndpointDto>(dto.Endpoint).InlineGatewayToken.ShouldBe("********");
            dto.Endpoint.ShouldNotContain("-9");
            dto.Endpoint.ShouldNotContain(Envelope);
            dto.Endpoint.ShouldContain("BaseUrl");
        }
    }

    [Fact]
    public async Task ConcurrentReadersAndWriters_NeverSeeAHalfProtectedOrUnreadableToken()
    {
        var id = await SeedAsync(EndpointJson("legacy-gw", "legacy-hk"));
        var failures = new System.Collections.Concurrent.ConcurrentBag<string>();

        var writers = Enumerable.Range(0, 4).Select(n => Task.Run(async () =>
        {
            try { await UpdateAsync(id, $"https://oc.example/w{n}").ConfigureAwait(false); }
            catch (DbUpdateException) { /* a lost race on the same row is acceptable; what matters is the stored value */ }
        }));

        var readers = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            var tokens = await ContributedTokensAsync(id).ConfigureAwait(false);

            if (tokens != ("legacy-gw", "legacy-hk")) failures.Add($"{tokens.Gateway}|{tokens.Hooks}");
        }));

        await Task.WhenAll(writers.Concat(readers)).ConfigureAwait(false);

        failures.ShouldBeEmpty();
        (await ContributedTokensAsync(id)).ShouldBe(("legacy-gw", "legacy-hk"));
    }
}
