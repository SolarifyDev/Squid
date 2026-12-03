using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Server;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Server;

namespace Squid.IntegrationTests.Services.Server;

/// <summary>
/// Real Postgres and real DI: what an agent reports it trusts travels through the recorder into the machine row's capabilities JSON, and the rotation status
/// service reads it back from there (on any pod) to tell the operator which agents have confirmed the next certificate.
/// </summary>
public class IntegrationServerCertificateRotation : IntegrationTestBase<IntegrationServerCertificateRotation>
{
    private const string Old = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Next = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    public IntegrationServerCertificateRotation() : base("ServerCertificateRotation", "squid_it_server_cert_rotation")
    {
    }

    [Fact]
    public async Task ReportedTrust_RoundTripsThroughTheMachineRow_AndDrivesTheRotationStatus()
    {
        var confirmed = await InsertMachineAsync("TentaclePolling").ConfigureAwait(false);
        var pending = await InsertMachineAsync("TentacleListening").ConfigureAwait(false);
        var oldAgent = await InsertMachineAsync("KubernetesAgent").ConfigureAwait(false);
        var neverProbed = await InsertMachineAsync("TentaclePolling").ConfigureAwait(false);
        var notHalibut = await InsertMachineAsync("KubernetesApi").ConfigureAwait(false);

        await RecordAsync(confirmed, trust: $"{Old},{Next}", advertises: true).ConfigureAwait(false);
        await RecordAsync(pending, trust: Old, advertises: true).ConfigureAwait(false);
        await RecordAsync(oldAgent, trust: null, advertises: false).ConfigureAwait(false);

        var status = await Status(Old, Next).ConfigureAwait(false);

        State(status, confirmed).ShouldBe(ServerCertificateRotationState.Confirmed);
        State(status, pending).ShouldBe(ServerCertificateRotationState.Pending);
        State(status, oldAgent).ShouldBe(ServerCertificateRotationState.Unsupported);
        State(status, neverProbed).ShouldBe(ServerCertificateRotationState.NotProbed);
        status.Machines.ShouldNotContain(m => m.MachineId == notHalibut, "a target that does not use Halibut has no certificate to rotate");
        status.ReadyToPromote.ShouldBeFalse();
    }

    [Fact]
    public async Task OnceEveryAgentConfirms_TheStatusSaysPromotionIsSafe()
    {
        var first = await InsertMachineAsync("TentaclePolling").ConfigureAwait(false);
        var second = await InsertMachineAsync("KubernetesAgent").ConfigureAwait(false);

        await RecordAsync(first, $"{Old},{Next}", true).ConfigureAwait(false);
        await RecordAsync(second, $"{Old},{Next}", true).ConfigureAwait(false);

        (await Status(Old, Next).ConfigureAwait(false)).ReadyToPromote.ShouldBeTrue();
    }

    [Fact]
    public async Task ARowWrittenBeforeTheTrustReportExisted_IsReadAsASupportingAgentThatReportedNothing()
    {
        var machineId = await InsertMachineAsync("TentaclePolling").ConfigureAwait(false);
        var legacyJson = "{\"os\":\"Linux\",\"agentVersion\":\"1.9.0\",\"supportedServices\":[\"IScriptService/v1\"]}";

        await Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync("UPDATE machine SET runtime_capabilities_json = {0}::jsonb, runtime_capabilities_updated_at = now() WHERE id = {1}", legacyJson, machineId)).ConfigureAwait(false);

        State(await Status(Old, Next).ConfigureAwait(false), machineId).ShouldBe(ServerCertificateRotationState.Unsupported);
    }

    private async Task RecordAsync(int machineId, string trust, bool advertises)
    {
        var response = new CapabilitiesResponse { AgentVersion = "2.0.0", SupportedServices = new List<string> { "IScriptService/v1" }, Metadata = new Dictionary<string, string> { ["os"] = "Linux" } };

        if (advertises) response.SupportedServices.Add(ServerCertificateCapabilities.V1);
        if (trust != null) response.Metadata[ServerCertificateCapabilities.TrustMetadataKey] = trust;

        await Run<IMachineCapabilitiesRecorder>(r => r.RecordAsync(machineId, response, default)).ConfigureAwait(false);
    }

    private async Task<ServerCertificateRotationDto> Status(string current, string next)
    {
        var identity = new FixedIdentity(current, next);

        return await Run<IServerCertificateRotationService, ServerCertificateRotationDto>(s => s.GetStatusAsync(default), b => b.RegisterInstance(identity).As<IServerCertificateIdentity>()).ConfigureAwait(false);
    }

    private static ServerCertificateRotationState State(ServerCertificateRotationDto status, int machineId) => status.Machines.Single(m => m.MachineId == machineId).State;

    private async Task<int> InsertMachineAsync(string style)
    {
        var machineId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var machine = new Machine
            {
                Name = $"rot-{Guid.NewGuid():N}",
                Roles = "[]",
                EnvironmentIds = "[]",
                Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = style, SubscriptionId = $"sub-{Guid.NewGuid():N}", Thumbprint = "AA11" }),
                SpaceId = 1,
                Slug = $"rot-{Guid.NewGuid():N}"[..20]
            };

            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);

            machineId = machine.Id;
        }).ConfigureAwait(false);

        return machineId;
    }

    private sealed class FixedIdentity(string current, string next) : IServerCertificateIdentity
    {
        public string Current { get; } = current;

        public string Next { get; } = next;

        public IReadOnlyList<string> Retired { get; } = Array.Empty<string>();
    }
}
