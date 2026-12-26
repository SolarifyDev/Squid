using System.Diagnostics;
using Serilog;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.ScriptExecution.State;
using Squid.Tentacle.ScriptExecution.V2;

namespace Squid.Tentacle.ScriptExecution;

/// <summary>
/// ScriptService V2 for the script-pod backend, as a thin layer over the V1 core: pod launch, the
/// pending queue and isolation mutex, terminal-result injection, recovery (#552) and the persisted
/// <see cref="ScriptStateStore"/> are reused. V2 adds explicit outcomes and a durable completion tombstone.
///
/// <para>Known limitation inherited from V1: pod logs are drained from an in-memory queue as they are read,
/// so a repeated poll with the same cursor does not replay lines already delivered.</para>
/// </summary>
public partial class ScriptPodService : IScriptServiceV2
{
    private readonly TicketLockStripes _ticketLocks = new();
    private ScriptTombstoneStore? _tombstones;

    internal ScriptTombstoneStore Tombstones
    {
        get => _tombstones ??= ScriptTombstoneStore.ForWorkspace(_tentacleSettings.WorkspacePath);
        set => _tombstones = value;
    }

    /// <summary>Test-only: runs between the two reads of <see cref="IsQueuedOrLaunching"/>, i.e. after the pending-queue read and before the in-flight read.</summary>
    internal Action? LaunchStateReadHookForTests { get; set; }

    /// <summary>Test-only: runs in V2 Cancel after the launch settle wait and before the ticket lock is taken.</summary>
    internal Action? BeforeCancelLockHookForTests { get; set; }

    /// <summary>Test-only: how long V2 Cancel waits for an in-flight launch to settle before it hands the cancel to the launcher.</summary>
    internal TimeSpan LaunchSettleTimeoutForTests { get; set; } = LaunchSettleTimeout;

    // The launch (disk check, pod creation) runs OUTSIDE the ticket lock, see StartOnce: the lock is one of 64 shared stripes, so a slow Kubernetes
    // API or workspace would stall every unrelated ticket in the stripe. The in-flight flag, set under the lock, makes a duplicate Start answer Pending.
    public ScriptStatusResponseV2 StartScript(StartScriptCommandV2 command)
    {
        var ticket = command.ScriptTicket;

        ScriptStatusResponseV2? Known() => TryPeekStatusV2(ticket, out var known) ? known : null;

        ScriptStatusResponseV2 Started(ScriptStatusResponse v1)
            => v1.State != ProcessState.Pending && TryPeekStatusV2(ticket, out var started) ? started! : MapStartAnswerV2(v1);

        return StartOnce(ScriptV2Mapping.ToV1(command), Known, Started);
    }

    // The ticket left memory right after the start (a V1 Cancel or Complete raced it): answer what the start did, never a queued script as Completed(0).
    private ScriptStatusResponseV2 MapStartAnswerV2(ScriptStatusResponse v1)
        => v1.State == ProcessState.Pending ? ScriptV2Mapping.Pending(v1.Ticket, 0) : MapLiveV1Status(v1);

    public ScriptStatusResponseV2 GetStatus(ScriptStatusRequestV2 request)
    {
        var ticket = request.Ticket;

        // Launch state FIRST, see IsQueuedOrLaunching: a ticket read as "not launching" has either not started or already been tracked.
        var launching = IsQueuedOrLaunching(ticket.TaskId);

        if (IsKnownInMemoryV2(ticket.TaskId) && TryReadLiveStatusV2(request, out var live)) return live!;

        // The pod is being launched: its persisted state says Starting (or does not exist yet), which must not read as lost or unknown.
        if (launching) return ScriptV2Mapping.Pending(ticket, request.LastLogSequence);

        return ReadFinalStatusV2(ticket, request.LastLogSequence);
    }

    public ScriptStatusResponseV2 CancelScript(CancelScriptCommandV2 command)
    {
        AwaitLaunchSettledV2(command.Ticket.TaskId);
        BeforeCancelLockHookForTests?.Invoke();

        var response = CancelPodScript(command.Ticket, command.LastLogSequence, processQueue: true, out var resultLost, command.FenceUnknownTicket, v2: true);
        if (response == null) return ScriptV2Mapping.Unknown(command.Ticket, command.LastLogSequence);
        if (response.State != ProcessState.Complete)
            return ScriptV2Mapping.Pending(command.Ticket, command.LastLogSequence);

        if (resultLost)
            return ScriptV2Mapping.Lost(command.Ticket, response);

        return ScriptV2Mapping.FromV1Terminal(response);
    }

    public CompleteScriptResponseV2 CompleteScript(CompleteScriptCommandV2 command)
    {
        var ticket = command.Ticket;
        ScriptPodContext? taken = null;

        if (_podStopsRequested.ContainsKey(ticket.TaskId) || _podStopsInProgress.ContainsKey(ticket.TaskId))
            return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, command.LastLogSequence));

        // Waiting for the pod to terminate (up to 30s) and reading its exit code: done before taking the ticket lock, which is shared with unrelated tickets.
        var awaited = AwaitPodTerminationV2(ticket.TaskId);

        try
        {
            lock (_ticketLocks.For(ticket.TaskId))
            {
                var launching = IsQueuedOrLaunching(ticket.TaskId);

                if (_podStopsRequested.ContainsKey(ticket.TaskId) || _podStopsInProgress.ContainsKey(ticket.TaskId))
                    return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, command.LastLogSequence));

                if (IsUnawaitedPodV2(ticket.TaskId, awaited?.Context)) return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, command.LastLogSequence));

                if (_terminalResults.ContainsKey(ticket.TaskId) || _scripts.ContainsKey(ticket.TaskId)) return CompleteLiveV2(command, awaited?.ExitCode, out taken);

                if (launching || _pendingScripts.ContainsKey(ticket.TaskId)) return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, command.LastLogSequence));

                return CompleteNotLiveV2(ticket);
            }
        }
        finally
        {
            if (taken != null) ReleaseCompletedPodV2(taken);
        }
    }

    // The result is recorded by now: the pod is deleted and its isolation mutex freed (launching the next queued script) outside the shared ticket lock.
    // A failed delete does not fail the Complete; the pod monitor removes a finished pod nobody tracks.
    private void ReleaseCompletedPodV2(ScriptPodContext pod)
    {
        try
        {
            DeleteScriptPod(pod);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete script pod {PodName} of completed ticket {TicketId}", pod.PodName, pod.TicketId);
        }

        ReleaseMutexAndProcessPending(pod.TicketId);
    }

    private const int LaunchSettlePollMilliseconds = 20;

    private static readonly TimeSpan LaunchSettleTimeout = TimeSpan.FromSeconds(30);

    private void AwaitLaunchSettledV2(string ticketId)
    {
        var waited = Stopwatch.StartNew();

        while (_startsInFlight.ContainsKey(ticketId) && waited.Elapsed < LaunchSettleTimeoutForTests)
            Thread.Sleep(LaunchSettlePollMilliseconds);
    }

    private sealed record AwaitedPodV2(ScriptPodContext Context, int ExitCode);

    // Stops the log stream, waits (bounded) for the tracked pod to terminate and reads its exit code. Must run without the ticket lock.
    private AwaitedPodV2? AwaitPodTerminationV2(string ticketId)
    {
        if (!_scripts.TryGetValue(ticketId, out var ctx) || !CanCompletePod(ctx)) return null;

        StopLogStream(ctx);
        _podManager.WaitForPodTermination(ctx.PodName, PodTerminationWait);

        return new AwaitedPodV2(ctx, ReadPodExitCode(ctx));
    }

    // A pod that became tracked after the wait above looked is not finalised unawaited: the caller retries and the next Complete waits for it.
    private bool IsUnawaitedPodV2(string ticketId, ScriptPodContext? awaited)
        => !_terminalResults.ContainsKey(ticketId) && _scripts.TryGetValue(ticketId, out var current) && !ReferenceEquals(current, awaited);

    /// <summary>
    /// A ticket launches by moving pending queue -> in-flight set -> tracked pod, adding to each next set before leaving the previous
    /// one, so it is always in at least one of them. These reads are not atomic: scanning in the SAME direction (pending, then in-flight,
    /// then the tracked/persisted state the caller reads afterwards) cannot miss a ticket that moves between them, whereas any other order
    /// can, and a miss reads as lost or unknown (the server re-dispatches). Callers take this snapshot before any other lookup.
    /// </summary>
    private bool IsQueuedOrLaunching(string ticketId)
    {
        var queued = _pendingScripts.ContainsKey(ticketId);

        LaunchStateReadHookForTests?.Invoke();

        return queued || _startsInFlight.ContainsKey(ticketId);
    }

    // In the direction a ticket moves (pending -> tracked -> terminal), see PublishTerminalThenForget: a lock-free read cannot miss a ticket in transit.
    private bool IsKnownInMemoryV2(string ticketId)
    {
        var queued = _pendingScripts.ContainsKey(ticketId);
        var tracked = _scripts.ContainsKey(ticketId);

        KnownInMemoryReadHookForTests?.Invoke();

        return queued || tracked || _terminalResults.ContainsKey(ticketId);
    }

    /// <summary>Test-only: runs between the pending/tracked reads and the terminal read of <see cref="IsKnownInMemoryV2"/>.</summary>
    internal Action? KnownInMemoryReadHookForTests { get; set; }

    private bool TryPeekStatusV2(ScriptTicket ticket, out ScriptStatusResponseV2? status)
    {
        var ticketId = ticket.TaskId;
        var launching = IsQueuedOrLaunching(ticketId);

        status = true switch
        {
            _ when _terminalResults.TryGetValue(ticketId, out var terminal) => MapTerminalV2(terminal.Response),
            _ when _scripts.TryGetValue(ticketId, out var ctx) => ScriptV2Mapping.Running(ticket, new List<ProcessOutput>(), ctx.LogSequence),
            _ when launching || _pendingScripts.ContainsKey(ticketId) => ScriptV2Mapping.Pending(ticket, 0),
            _ => null
        };

        return status != null || TryBuildPersistedStatusV2(ticket, out status) || TryReadTombstoneStatusV2(ticket, out status);
    }

    // A released ticket already ran: a delayed or duplicate Start answers with its recorded result instead of launching another pod.
    private bool TryReadTombstoneStatusV2(ScriptTicket ticket, out ScriptStatusResponseV2? status)
    {
        var tombstone = Tombstones.TryRead(ticket.TaskId);

        status = tombstone != null ? ScriptV2Mapping.FromTombstone(ticket, tombstone, 0) : null;

        return status != null;
    }

    // A terminal result injected for a script the agent lost track of is ResultLost, not a Completed exit code.
    private ScriptStatusResponseV2 MapTerminalV2(ScriptStatusResponse v1)
        => _lostResults.ContainsKey(v1.Ticket.TaskId) ? ScriptV2Mapping.Lost(v1.Ticket, v1.Logs, v1.NextLogSequence) : ScriptV2Mapping.FromV1Terminal(v1);

    // The V1 read may race a concurrent Complete that consumes the entry; if the ticket left memory while we
    // read, V1 answered UnknownResult for it, so discard that and let the persisted/tombstone path decide.
    private bool TryReadLiveStatusV2(ScriptStatusRequestV2 request, out ScriptStatusResponseV2? status)
    {
        var ticket = request.Ticket;
        var v1 = GetStatus(new ScriptStatusRequest(ticket, request.LastLogSequence));

        status = null;

        if (!IsKnownInMemoryV2(ticket.TaskId)) return false;

        status = _pendingScripts.ContainsKey(ticket.TaskId) ? ScriptV2Mapping.Pending(ticket, request.LastLogSequence) : MapLiveV1Status(v1);
        return true;
    }

    private ScriptStatusResponseV2 MapLiveV1Status(ScriptStatusResponse v1)
        => v1.State switch
        {
            ProcessState.Complete => MapTerminalV2(v1),
            ProcessState.Pending => ScriptV2Mapping.Pending(v1.Ticket, v1.NextLogSequence),
            _ => ScriptV2Mapping.Running(v1.Ticket, v1.Logs, v1.NextLogSequence)
        };

    private bool TryBuildPersistedStatusV2(ScriptTicket ticket, out ScriptStatusResponseV2? status)
    {
        status = null;

        var store = _stateStoreFactory.Create(WorkspaceFor(ticket.TaskId));

        if (!store.Exists()) return false;

        if (!TryLoadPersistedState(store, out var state))
        {
            status = ScriptV2Mapping.Lost(ticket, new List<ProcessOutput>(), 0);
            return true;
        }

        if (state.Progress == ScriptProgress.Pending) return false;

        status = ClassifyPersistedStateV2(ticket, state);
        return true;
    }

    // Not in memory means no pod is being tracked: a recorded exit code is the result, anything else is lost
    // (recovery already re-attached every pod that still exists).
    private static ScriptStatusResponseV2 ClassifyPersistedStateV2(ScriptTicket ticket, ScriptState state)
    {
        if (state.IsComplete() && state.ExitCode is { } code)
            return ScriptV2Mapping.Completed(ticket, code, new List<ProcessOutput>(), state.NextLogSequence);

        return ScriptV2Mapping.Lost(ticket, new List<ProcessOutput>(), state.NextLogSequence);
    }

    private static bool TryLoadPersistedState(IScriptStateStore store, out ScriptState state)
    {
        try
        {
            state = store.Load();
            return true;
        }
        catch (Exception)
        {
            state = new ScriptState();
            return false;
        }
    }


    private CompleteScriptResponseV2 CompleteLiveV2(CompleteScriptCommandV2 command, int? awaitedExitCode, out ScriptPodContext? taken)
    {
        var ticket = command.Ticket;
        var lost = _lostResults.ContainsKey(ticket.TaskId);
        var recorded = false;

        bool RecordFinal(ScriptStatusResponse response)
        {
            recorded = true;

            return Tombstones.TryWrite(ScriptV2Mapping.ToTombstone(MapFinalV2(response, lost), DateTimeOffset.UtcNow));
        }

        var v1 = CompleteScriptCore(new CompleteScriptCommand(ticket, command.LastLogSequence), new DeferredCompletion(RecordFinal, awaitedExitCode), out taken);

        var final = MapFinalV2(v1, lost);

        if (!recorded) Tombstones.Write(ScriptV2Mapping.ToTombstone(final, DateTimeOffset.UtcNow));

        return ScriptV2Mapping.Released(final);
    }

    private static ScriptStatusResponseV2 MapFinalV2(ScriptStatusResponse v1, bool lost)
        => lost ? ScriptV2Mapping.Lost(v1.Ticket, v1.Logs, v1.NextLogSequence) : ScriptV2Mapping.FromV1Terminal(v1);

    private CompleteScriptResponseV2 CompleteNotLiveV2(ScriptTicket ticket)
    {
        if (_ticketLedger.IsStartFenced(ticket.TaskId))
            return ScriptV2Mapping.AlreadyReleased(ticket);

        if (!TryBuildPersistedStatusV2(ticket, out var persisted))
            return Tombstones.TryRead(ticket.TaskId) != null ? ScriptV2Mapping.AlreadyReleased(ticket) : ScriptV2Mapping.NotKnown(ticket);

        var workDir = WorkspaceFor(ticket.TaskId);

        // Without a durable tombstone the persisted state is the only record of the result: keep it (a repeated Complete retries).
        if (Tombstones.TryWrite(ScriptV2Mapping.ToTombstone(persisted!, DateTimeOffset.UtcNow)))
        {
            DeletePersistedStateIfAny(workDir);
            CleanupWorkspace(workDir);
        }
        else
        {
            StateOnlyWorkspace.Scrub(workDir);
        }

        return ScriptV2Mapping.Released(persisted!);
    }

    private ScriptStatusResponseV2 ReadFinalStatusV2(ScriptTicket ticket, long lastLogSequence)
    {
        if (_ticketLedger.IsStartFenced(ticket.TaskId))
        {
            var fencedTombstone = Tombstones.TryRead(ticket.TaskId);
            if (fencedTombstone != null)
            {
                var knownStop = _ticketLedger.HasKnownTicketStop(ticket.TaskId);
                var fenceEpoch = _ticketLedger.ReadConfirmedStartFence(ticket.TaskId);
                return new ScriptStatusResponseV2(
                    ticket,
                    fencedTombstone.State,
                    fencedTombstone.State == ScriptStateV2.Completed ? fencedTombstone.ExitCode : 0,
                    new List<ProcessOutput>(),
                    lastLogSequence)
                {
                    StopConfirmed = knownStop || fenceEpoch != null,
                    KnownTicketStopConfirmed = knownStop,
                    StartFenceEpoch = fenceEpoch
                };
            }

            return ScriptV2Mapping.FromV1Terminal(ConfirmedPodStop(ticket, lastLogSequence));
        }

        if (_podStopsRequested.ContainsKey(ticket.TaskId) || _podStopsInProgress.ContainsKey(ticket.TaskId))
            return ScriptV2Mapping.Pending(ticket, lastLogSequence);

        if (TryBuildPersistedStatusV2(ticket, out var persisted)) return persisted!;

        var tombstone = Tombstones.TryRead(ticket.TaskId);

        return tombstone != null
            ? ScriptV2Mapping.FromTombstone(ticket, tombstone, lastLogSequence)
            : ScriptV2Mapping.Unknown(ticket, lastLogSequence);
    }
}
