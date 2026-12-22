using Squid.Core.Services.Machines.Upgrade;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

/// <summary>
/// Mediator bridge for the FE's real-time upgrade progress streaming endpoint
/// (B2/B3, 1.5.x). Reads the per-machine event timeline that
/// <see cref="DeploymentExecution.Tentacle.TentacleHealthCheckStrategy"/> saved, on whichever server it ran,
/// and projects internal <c>UpgradeEvent</c> records onto wire-friendly DTOs
/// so we don't leak internal types into the public Message contract.
///
/// <para>This handler is intentionally trivial: one row, no RPC, and a projection.</para>
/// </summary>
public sealed class GetUpgradeEventTimelineRequestHandler : IRequestHandler<GetUpgradeEventTimelineRequest, GetUpgradeEventTimelineResponse>
{
    private readonly IUpgradeTracePersistence _traces;

    public GetUpgradeEventTimelineRequestHandler(IUpgradeTracePersistence traces)
    {
        _traces = traces;
    }

    public async Task<GetUpgradeEventTimelineResponse> Handle(IReceiveContext<GetUpgradeEventTimelineRequest> context, CancellationToken cancellationToken)
    {
        var machineId = context.Message.MachineId;
        var trace = await _traces.LoadAsync(machineId, null, cancellationToken).ConfigureAwait(false);

        var data = new GetUpgradeEventTimelineResponseData
        {
            MachineId = machineId,
            Events = (trace?.Snapshot.Events ?? []).Select(MachineUpgradeFeed.ToDto).ToList()
        };

        return new GetUpgradeEventTimelineResponse { Data = data };
    }
}
