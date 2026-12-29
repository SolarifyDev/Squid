using Squid.Core.Services.Machines.Upgrade;
using Squid.Message.Requests.Machines;

namespace Squid.Core.Handlers.RequestHandlers.Machines;

/// <summary>
/// mediator bridge for the agent-reported upgrade-status
/// snapshot. Reads the per-machine <see cref="UpgradeStatusPayload"/>
/// (saved by
/// <see cref="DeploymentExecution.Tentacle.TentacleHealthCheckStrategy"/>
/// on every Capabilities health check) and projects it onto the
/// wire-friendly <see cref="UpgradeStatusDto"/>.
///
/// <para><b>Exposed contract — the structured <c>ExitCode</c> field</b>:
/// the WHOLE reason this endpoint exists separately from
/// <c>GetUpgradeEventTimelineRequest</c> is to surface the structured
/// integer exit code that ONLY appears in <c>last-upgrade.json</c> (NOT
/// in the JSONL events stream).  added the parser
/// support; this handler completes the chain to the operator.</para>
///
/// <para>One row, no RPC.</para>
/// </summary>
public sealed class GetUpgradeStatusRequestHandler : IRequestHandler<GetUpgradeStatusRequest, GetUpgradeStatusResponse>
{
    private readonly IUpgradeTracePersistence _traces;

    public GetUpgradeStatusRequestHandler(IUpgradeTracePersistence traces)
    {
        _traces = traces;
    }

    public async Task<GetUpgradeStatusResponse> Handle(IReceiveContext<GetUpgradeStatusRequest> context, CancellationToken cancellationToken)
    {
        var machineId = context.Message.MachineId;
        var trace = await _traces.LoadAsync(machineId, null, cancellationToken).ConfigureAwait(false);
        var payload = trace?.Snapshot.Status;

        var data = new GetUpgradeStatusResponseData
        {
            MachineId = machineId,
            Status = payload == null ? null : Project(payload)
        };

        return new GetUpgradeStatusResponse { Data = data };
    }

    /// <summary>
    /// Internal-type → wire-DTO projection. Field names + types mirror the
    /// agent's JSON shape; nullable handling preserves the
    /// "didn't write the field" vs "wrote the field with the default value"
    /// distinction (esp. <see cref="UpgradeStatusDto.ExitCode"/> = 0 vs null).
    /// </summary>
    internal static UpgradeStatusDto Project(UpgradeStatusPayload payload) => new()
    {
        SchemaVersion = payload.SchemaVersion,
        Status = payload.Status,
        TargetVersion = payload.TargetVersion,
        InstallMethod = payload.InstallMethod,
        Detail = payload.Detail,
        ExitCode = payload.ExitCode,
        StartedAt = payload.StartedAt,
        UpdatedAt = payload.UpdatedAt,
        ScriptPid = payload.ScriptPid
    };
}
