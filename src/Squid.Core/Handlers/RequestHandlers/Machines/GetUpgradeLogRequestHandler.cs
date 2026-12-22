using Squid.Core.Services.Machines.Upgrade;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

/// <summary>
/// Mediator bridge for B4's Phase B log fetch endpoint. Trivial — reads
/// the per-machine log text (saved
/// by <see cref="DeploymentExecution.Tentacle.TentacleHealthCheckStrategy"/>
/// on every Capabilities health check) and returns it verbatim.
///
/// <para>One row, no RPC.</para>
/// </summary>
public sealed class GetUpgradeLogRequestHandler : IRequestHandler<GetUpgradeLogRequest, GetUpgradeLogResponse>
{
    private readonly IUpgradeTracePersistence _traces;

    public GetUpgradeLogRequestHandler(IUpgradeTracePersistence traces)
    {
        _traces = traces;
    }

    public async Task<GetUpgradeLogResponse> Handle(IReceiveContext<GetUpgradeLogRequest> context, CancellationToken cancellationToken)
    {
        var machineId = context.Message.MachineId;
        var trace = await _traces.LoadAsync(machineId, null, cancellationToken).ConfigureAwait(false);

        var data = new GetUpgradeLogResponseData
        {
            MachineId = machineId,
            Log = trace?.Snapshot.Log ?? string.Empty
        };

        return new GetUpgradeLogResponse { Data = data };
    }
}
