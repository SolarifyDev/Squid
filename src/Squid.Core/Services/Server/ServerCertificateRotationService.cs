using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.Machines;
using Squid.Message.Enums;
using Squid.Message.Models.Server;

namespace Squid.Core.Services.Server;

public interface IServerCertificateRotationService : IScopedDependency
{
    /// <summary>The certificates a rotation involves and, per agent, whether it has confirmed the next one (from what each agent last reported trusting).</summary>
    Task<ServerCertificateRotationDto> GetStatusAsync(CancellationToken ct);
}

public sealed class ServerCertificateRotationService : IServerCertificateRotationService
{
    private static readonly HashSet<string> HalibutAgentStyles = new(StringComparer.Ordinal)
    {
        nameof(CommunicationStyle.TentaclePolling), nameof(CommunicationStyle.TentacleListening), nameof(CommunicationStyle.KubernetesAgent)
    };

    private readonly IServerCertificateIdentity _identity;
    private readonly IMachineDataProvider _machines;
    private readonly IMachineRuntimeCapabilitiesPersistence _capabilities;

    public ServerCertificateRotationService(IServerCertificateIdentity identity, IMachineDataProvider machines, IMachineRuntimeCapabilitiesPersistence capabilities)
    {
        _identity = identity;
        _machines = machines;
        _capabilities = capabilities;
    }

    public async Task<ServerCertificateRotationDto> GetStatusAsync(CancellationToken ct)
    {
        var machines = await _machines.GetMachinesAllSpacesLeastRecentlyCheckedFirstAsync(ct).ConfigureAwait(false);
        var reported = (await _capabilities.LoadAllAsync(ct).ConfigureAwait(false)).ToDictionary(r => r.MachineId, r => r.Capabilities);

        var rows = machines.Where(IsHalibutAgent).Select(m => ToRow(m, reported.GetValueOrDefault(m.Id))).OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();

        return BuildStatus(rows);
    }

    private ServerCertificateRotationMachineDto ToRow(Machine machine, MachineRuntimeCapabilities capabilities) => new()
    {
        MachineId = machine.Id,
        Name = machine.Name,
        SpaceId = machine.SpaceId,
        CommunicationStyle = EndpointJsonHelper.GetField(machine.Endpoint, "CommunicationStyle"),
        IsDisabled = machine.IsDisabled,
        AgentVersion = capabilities?.AgentVersion,
        State = ServerCertificateRotationPolicy.Classify(_identity, capabilities)
    };

    private ServerCertificateRotationDto BuildStatus(List<ServerCertificateRotationMachineDto> rows)
    {
        var blocking = rows.Where(r => !r.IsDisabled).ToList();

        return new ServerCertificateRotationDto
        {
            CurrentThumbprint = _identity.Current,
            NextThumbprint = _identity.Next,
            RetiredThumbprints = _identity.Retired.ToList(),
            ReadyToPromote = _identity.Next != null && blocking.All(r => r.State == ServerCertificateRotationState.Confirmed),
            ConfirmedCount = rows.Count(r => r.State == ServerCertificateRotationState.Confirmed),
            PendingCount = rows.Count(r => r.State == ServerCertificateRotationState.Pending),
            UnsupportedCount = rows.Count(r => r.State == ServerCertificateRotationState.Unsupported),
            NotProbedCount = rows.Count(r => r.State == ServerCertificateRotationState.NotProbed),
            Machines = rows
        };
    }

    private static bool IsHalibutAgent(Machine machine) => HalibutAgentStyles.Contains(EndpointJsonHelper.GetField(machine.Endpoint, "CommunicationStyle") ?? string.Empty);
}
