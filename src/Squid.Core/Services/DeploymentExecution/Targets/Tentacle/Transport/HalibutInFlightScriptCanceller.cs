using Halibut;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Machines;
using Squid.Core.Settings.Halibut;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.DeploymentExecution.Tentacle;

/// <summary>
/// <see cref="IInFlightScriptCanceller"/> for Tentacle agents: reads the task's recorded tickets and sends each one a CancelScript through the SAME
/// dispatcher (and so retry rules and wire version) the strategy used to start it — the version recorded with the ticket wins over whatever the
/// agent advertises now, because a script started in one dialect can only be addressed in that dialect.
/// </summary>
public sealed class HalibutInFlightScriptCanceller : IInFlightScriptCanceller
{
    /// <summary>Slack on top of the cancel retry budget before one agent's cancel is abandoned, so a call that ignores its budget cannot block a cancel.</summary>
    internal static readonly TimeSpan DefaultCancelGrace = TimeSpan.FromSeconds(5);

    private readonly IInFlightScriptStore _store;
    private readonly IMachineDataProvider _machines;
    private readonly IScriptDispatcherSelector _selector;
    private readonly IHalibutScriptObserver _observer;
    private readonly IMachineCapabilitiesRefresher _capabilitiesRefresher;
    private readonly RpcRetryHandler _retry;
    private readonly TimeSpan _grace;
    private readonly TimeProvider _time;

    public HalibutInFlightScriptCanceller(IInFlightScriptStore store, IMachineDataProvider machines, IScriptDispatcherSelector selector, IHalibutScriptObserver observer, HalibutSetting halibutSetting, IMachineCapabilitiesRefresher capabilitiesRefresher = null) : this(store, machines, selector, observer, new RpcRetryHandler(halibutSetting.RpcRetry), capabilitiesRefresher: capabilitiesRefresher)
    {
    }

    internal HalibutInFlightScriptCanceller(IInFlightScriptStore store, IMachineDataProvider machines, IScriptDispatcherSelector selector, IHalibutScriptObserver observer, RpcRetryHandler retry, TimeSpan? grace = null, IMachineCapabilitiesRefresher capabilitiesRefresher = null, TimeProvider time = null)
    {
        _store = store;
        _machines = machines;
        _selector = selector;
        _observer = observer;
        _capabilitiesRefresher = capabilitiesRefresher;
        _retry = retry;
        _grace = grace ?? DefaultCancelGrace;
        _time = time;
    }

    public async Task CancelAllAsync(int serverTaskId, CancellationToken ct = default) =>
        await CancelRecordedScriptsAsync(serverTaskId, waitForStop: false, clearConfirmed: false, ct).ConfigureAwait(false);

    internal Task<bool> TryCancelAllAsync(int serverTaskId, CancellationToken ct = default) =>
        CancelRecordedScriptsAsync(serverTaskId, waitForStop: true, clearConfirmed: false, ct);

    public Task<bool> TryCancelAllAndClearAsync(int serverTaskId, CancellationToken ct = default) =>
        CancelRecordedScriptsAsync(serverTaskId, waitForStop: true, clearConfirmed: true, ct);

    private async Task<bool> CancelRecordedScriptsAsync(int serverTaskId, bool waitForStop, bool clearConfirmed, CancellationToken ct)
    {
        var scripts = await ListScriptsAsync(serverTaskId, ct).ConfigureAwait(false);

        if (scripts == null) return false;
        if (scripts.Count == 0) return true;

        Log.Information("[Cancel] Task {TaskId} has {Count} in-flight agent script(s); cancelling them before its checkpoint is released", serverTaskId, scripts.Count);

        var endpoints = await ResolveEndpointsAsync(scripts, ct).ConfigureAwait(false);

        var confirmed = await Task.WhenAll(scripts.Select(script => CancelOneAsync(serverTaskId, script, endpoints, waitForStop, ct))).ConfigureAwait(false);

        // The store shares the scoped DbContext. Persist each confirmed stop serially even on partial failure,
        // so already-stopped targets are cleared and cannot wedge future sweeps if they restart with a new epoch.
        var allCleared = true;
        if (clearConfirmed)
        {
            for (var i = 0; i < scripts.Count; i++)
            {
                if (!confirmed[i]) continue;

                try
                {
                    await _store.ClearIfCurrentAsync(serverTaskId, scripts[i].Slot, scripts[i].Ticket, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    Log.Warning(ex, "[Cancel] Could not clear confirmed script {Ticket} on machine {MachineId} for task {TaskId}", scripts[i].Ticket, scripts[i].Slot.MachineId, serverTaskId);
                    allCleared = false;
                }
            }
        }

        return allCleared && confirmed.All(stopped => stopped);
    }

    private async Task<IReadOnlyList<InFlightScript>> ListScriptsAsync(int serverTaskId, CancellationToken ct)
    {
        try
        {
            return await _store.ListAsync(serverTaskId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "[Cancel] Could not read the in-flight scripts of task {TaskId}; their agent scripts are not cancelled", serverTaskId);

            return null;
        }
    }

    // One agent failing must not stop the others, nor the cancel itself.
    private async Task<bool> CancelOneAsync(int serverTaskId, InFlightScript script, IReadOnlyDictionary<int, ServiceEndPoint> endpoints, bool waitForStop, CancellationToken ct)
    {
        try
        {
            return await CancelOnAgentAsync(serverTaskId, script, endpoints, waitForStop, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "[Cancel] Could not cancel script {Ticket} on machine {MachineId} for task {TaskId}; it may keep running on the agent", script.Ticket, script.Slot.MachineId, serverTaskId);
            return false;
        }
    }

    private async Task<bool> CancelOnAgentAsync(int serverTaskId, InFlightScript script, IReadOnlyDictionary<int, ServiceEndPoint> endpoints, bool waitForStop, CancellationToken ct)
    {
        if (script.Protocol == null)
        {
            Log.Warning("[Cancel] Script {Ticket} of task {TaskId} was dispatched with a protocol this server does not know; not cancelling it", script.Ticket, serverTaskId);
            return false;
        }

        ServiceEndPoint endpoint;
        if (script.Endpoint is { } pinned)
            endpoint = EndpointJsonHelper.CreateHalibutEndpoint(pinned.Uri, pinned.Thumbprint);
        else if (!endpoints.TryGetValue(script.Slot.MachineId, out endpoint))
        {
            Log.Warning("[Cancel] No original endpoint is recorded for script {Ticket} on machine {MachineId}; stop cannot be confirmed", script.Ticket, script.Slot.MachineId);
            return false;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_retry.CancelBudget + _grace);
        var requiresStrictStopProof = script.Endpoint?.StopProofRequired == true
            || !string.IsNullOrEmpty(script.Endpoint?.StopFenceEpoch);
        var stopProofExplicitlyNotRequired = script.Endpoint?.StopProofRequired == false
            && string.IsNullOrEmpty(script.Endpoint?.StopFenceEpoch);
        var capabilities = waitForStop && !requiresStrictStopProof
            ? await RefreshCapabilitiesAsync(script.Slot.MachineId, endpoint, deadline.Token).ConfigureAwait(false)
            : null;
        var legacy = waitForStop && !requiresStrictStopProof && ProtocolDowngrade.CapabilitiesAllowLegacyStopConfirmation(capabilities);
        var context = new ScriptSessionContext(_retry, _retry.CancelBudget, CancellationToken.None, _observer, new CancelDowngradeFallback(_selector, _capabilitiesRefresher, _grace, _time))
        {
            FenceUnknownTicket = requiresStrictStopProof || waitForStop
        };
        var session = _selector.ForVersion(script.Protocol.Value).Open(endpoint, context);
        var ticket = new ScriptTicket(script.Ticket);
        var outcome = await ProtocolDowngrade.CancelAsync(session, context, new CancelTarget(script.Slot.MachineId, endpoint, ticket), deadline.Token, waitForStop, verifyLegacyTicket: legacy).ConfigureAwait(false);

        var status = outcome.Status;
        var matchingTicket = status.Ticket?.TaskId == ticket.TaskId;
        var matchingCompleted = status.State == AgentScriptState.Completed && matchingTicket;
        var stopped = status.ConfirmsStopFor(ticket, script.Endpoint?.StopFenceEpoch)
            || (legacy && outcome.LegacyTicketKnown && matchingCompleted
                && status.ExitCode != Squid.Message.Constants.ScriptExitCodes.UnknownResult
                && !status.StopConfirmed && !status.KnownTicketStopConfirmed && string.IsNullOrEmpty(status.StartFenceEpoch))
            || (stopProofExplicitlyNotRequired && matchingTicket
                && ((status.State == AgentScriptState.Completed && status.StopConfirmed && !string.IsNullOrEmpty(status.StartFenceEpoch))
                    || ((capabilities?.IsMacOS == true || capabilities?.LacksKubernetesPodStopProof == true) && status.IsTerminal)));

        if (waitForStop && !stopped && outcome.Status.IsTerminal)
            Log.Warning("[Cancel] Agent did not provide verified stop evidence for ticket {Ticket} of task {TaskId}. The checkpoint is retained", script.Ticket, serverTaskId);
        Log.Information("[Cancel] Script {Ticket} (protocol {Protocol}) on machine {MachineId} for task {TaskId} reported {State}", script.Ticket, outcome.Version, script.Slot.MachineId, serverTaskId, outcome.Status.State);
        return stopped;
    }

    private async Task<MachineRuntimeCapabilities> RefreshCapabilitiesAsync(int machineId, ServiceEndPoint endpoint, CancellationToken ct)
    {
        if (_capabilitiesRefresher == null) return null;

        // Use the original endpoint's live answer, never a version string or a cached health check.
        // This also handles checkpoints written before the requirement was persisted.
        return await _capabilitiesRefresher.RefreshFromAgentAsync(machineId, endpoint, ct)
            .WaitAsync(ct).ConfigureAwait(false);
    }

    // Every database read happens here, one at a time: the machine provider uses the caller's single scoped DbContext, which EF refuses to use from
    // several concurrent operations. Only the agent RPCs that follow run in parallel. A machine that cannot be read is left out, so only its scripts are skipped.
    private async Task<IReadOnlyDictionary<int, ServiceEndPoint>> ResolveEndpointsAsync(IReadOnlyList<InFlightScript> scripts, CancellationToken ct)
    {
        var endpoints = new Dictionary<int, ServiceEndPoint>();

        foreach (var machineId in scripts.Where(s => s.Endpoint == null).Select(s => s.Slot.MachineId).Distinct())
        {
            var endpoint = await ResolveEndpointAsync(machineId, ct).ConfigureAwait(false);

            if (endpoint != null) endpoints[machineId] = endpoint;
        }

        return endpoints;
    }

    private async Task<ServiceEndPoint> ResolveEndpointAsync(int machineId, CancellationToken ct)
    {
        try
        {
            var machine = await _machines.GetMachinesByIdAsync(machineId, ct).ConfigureAwait(false);

            if (machine == null)
            {
                Log.Warning("[Cancel] Machine {MachineId} no longer exists; its in-flight scripts cannot be cancelled", machineId);
                return null;
            }

            return HalibutMachineExecutionStrategy.ParseMachineEndpoint(machine);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Log.Warning(ex, "[Cancel] Could not resolve machine {MachineId}; its in-flight scripts may keep running on the agent", machineId);
            return null;
        }
    }
}
