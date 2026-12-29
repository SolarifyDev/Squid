using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Serilog;
using Squid.Tentacle.ScriptExecution.State;
using Squid.Tentacle.ScriptExecution.V2;

namespace Squid.Tentacle.ScriptExecution;

/// <summary>
/// ScriptService V2 over the SAME core as V1: the state store, sequenced log, isolation mutex, persisted
/// exit code, drain marker and orphan-PID liveness are all reused; V2 only adds explicit outcomes
/// (UnknownTicket / ResultLost / AlreadyCompleted) and per-ticket idempotency on top.
/// </summary>
public partial class LocalScriptService
{
    public ScriptStatusResponseV2 StartScript(StartScriptCommandV2 command)
    {
        var ticket = command.ScriptTicket;
        var v1 = ScriptV2Mapping.ToV1(command);

        return StartOnce(v1, () => PeekKnownV2(ticket), () => ScriptV2Mapping.Pending(ticket, 0),
            () => ScriptV2Mapping.FromV1Terminal(Stopped(ticket, 0)), () => LaunchClaimedV2(v1));
    }

    // Under the ticket lock, after the pre-lock drain: the tracked or persisted script, else the tombstone of a released ticket.
    private ScriptStatusResponseV2? PeekKnownV2(ScriptTicket ticket)
    {
        if (TryBuildStatusV2(ticket, 0, out var known, drain: false)) return known;

        return TryReadTombstoneStatusV2(ticket, out known) ? known : null;
    }

    // V2 answers a known ticket before it gates a new one: drain and admission are checked once the ticket is claimed.
    private ScriptStatusResponseV2 LaunchClaimedV2(StartScriptCommand command)
    {
        var v1 = RejectClaimedStart(command) ?? LaunchClaimed(command);

        if (TryBuildStatusV2(command.ScriptTicket, 0, out var started)) return started!;
        return v1.State == ProcessState.Complete ? ScriptV2Mapping.FromV1Terminal(v1) : ScriptV2Mapping.Pending(v1.Ticket, 0);
    }

    private ScriptStatusResponse? RejectClaimedStart(StartScriptCommand command)
    {
        var rejection = _draining ? BuildDrainRejection(command) : TryEvaluateAdmission(command, out var denial) ? denial : null;

        if (rejection != null) EndStartClaim(command.ScriptTicket.TaskId);

        return rejection;
    }

    public ScriptStatusResponseV2 GetStatus(ScriptStatusRequestV2 request)
    {
        // Read the flag BEFORE the state lookup: a Start that writes its state and then leaves _startsInFlight between the two
        // reads would otherwise look unknown, and UnknownTicket makes the server re-dispatch (the script runs twice).
        var startInFlight = _startsInFlight.ContainsKey(request.Ticket.TaskId);

        if (TryBuildStatusV2(request.Ticket, request.LastLogSequence, out var status)) return status!;

        // A Start still waiting for the isolation mutex has no state file yet.
        if (startInFlight) return ScriptV2Mapping.Pending(request.Ticket, request.LastLogSequence);
        if (_ticketLedger.IsStartFenced(request.Ticket.TaskId))
        {
            var fencedTombstone = _tombstones.TryRead(request.Ticket.TaskId);
            if (fencedTombstone != null)
            {
                var knownStop = _ticketLedger.HasKnownLocalTicketStop(request.Ticket.TaskId);
                var fenceEpoch = _ticketLedger.ReadConfirmedStartFence(request.Ticket.TaskId);
                return new ScriptStatusResponseV2(
                    request.Ticket,
                    fencedTombstone.State,
                    fencedTombstone.State == ScriptStateV2.Completed ? fencedTombstone.ExitCode : 0,
                    new List<ProcessOutput>(),
                    request.LastLogSequence)
                {
                    StopConfirmed = knownStop || fenceEpoch != null,
                    KnownTicketStopConfirmed = knownStop,
                    StartFenceEpoch = fenceEpoch
                };
            }

            return ScriptV2Mapping.FromV1Terminal(Stopped(request.Ticket, request.LastLogSequence));
        }

        return ReadReleasedStatusV2(request.Ticket, request.LastLogSequence);
    }

    public bool CanTellNews(ScriptTicket ticket) => _startsInFlight.ContainsKey(ticket.TaskId) || _scripts.ContainsKey(ticket.TaskId);

    // In flight is read first, as in GetStatus: a start that is tracked between the two reads must not look like one that is gone.
    public bool HasNews(ScriptTicket ticket, long lastLogSequence)
    {
        var startInFlight = _startsInFlight.ContainsKey(ticket.TaskId);

        if (!_scripts.TryGetValue(ticket.TaskId, out var running)) return !startInFlight;

        // A cancelled script has ended once the cancel is recorded: answered as soon as its process is gone, it would read as an ordinary exit.
        return running.LogSequence > lastLogSequence || (running.V2CancelIssued ? running.V2Canceled : !IsProcessRunning(running));
    }

    public ScriptStatusResponseV2 CancelScript(CancelScriptCommandV2 command)
    {
        var ticket = command.Ticket;

        if (TryHandCancelToStarter(ticket, CancelOrigin.V2, out _))
            return ScriptV2Mapping.Pending(ticket, command.LastLogSequence);

        if (_scripts.TryGetValue(ticket.TaskId, out var live) && !live.RequireProcessTreeStop)
            return CancelOutsideStartV2(ticket, command.LastLogSequence, command.FenceUnknownTicket);

        return CancelLocalV2(ticket, command.LastLogSequence, command.FenceUnknownTicket);
    }

    private ScriptStatusResponseV2 CancelLocalV2(ScriptTicket ticket, long lastLogSequence, bool fenceUnknownTicket)
    {
        var status = CancelLocal(ticket, lastLogSequence, reportNaturalExit: true, out var resultLost, fenceUnknownTicket);
        if (status == null) return ScriptV2Mapping.Unknown(ticket, lastLogSequence);
        if (status.State == ProcessState.Running) return ScriptV2Mapping.Running(ticket, status.Logs, status.NextLogSequence);
        if (status.State != ProcessState.Complete)
            return ScriptV2Mapping.Pending(ticket, lastLogSequence);

        if (resultLost)
            return ScriptV2Mapping.Lost(ticket, status);

        return ScriptV2Mapping.FromV1Terminal(status);
    }

    private ScriptStatusResponseV2 CancelOutsideStartV2(ScriptTicket ticket, long lastLogSequence, bool fenceUnknownTicket = false)
    {
        // Kill + bounded drain happen OUTSIDE the ticket lock: the lock is one of 64 shared stripes, so waiting on a
        // process or its output pipe while holding it would stall unrelated tickets.
        RunningScript? toCancel = null;
        lock (_ticketLocks.For(ticket.TaskId))
        {
            if (_scripts.TryGetValue(ticket.TaskId, out var live) && !live.RequireProcessTreeStop)
            {
                if (live.CancelInProgress)
                    return ScriptV2Mapping.Pending(ticket, lastLogSequence);

                if (ShouldIssueCancelV2(live))
                {
                    live.CancelInProgress = true;
                    toCancel = live;
                }
            }
        }

        if (toCancel != null)
        {
            try
            {
                IssueCancelV2(ticket, toCancel);
            }
            finally
            {
                lock (_ticketLocks.For(ticket.TaskId))
                    toCancel.CancelInProgress = false;
            }
        }

        DrainOutputOutsideTicketLock(ticket);

        lock (_ticketLocks.For(ticket.TaskId))
        {
            if (_scripts.TryGetValue(ticket.TaskId, out var running) && !running.RequireProcessTreeStop)
            {
                if (running.CancelInProgress)
                    return ScriptV2Mapping.Pending(ticket, lastLogSequence);

                return CancelRunningV2(ticket, lastLogSequence, running);
            }
        }

        return CancelLocalV2(ticket, lastLogSequence, fenceUnknownTicket);
    }

    private static bool ShouldIssueCancelV2(RunningScript running) => !running.V2CancelIssued && !running.V2Canceled && IsProcessRunning(running);

    internal Action? BeforeIssueCancelV2HookForTests { get; set; }

    private void IssueCancelV2(ScriptTicket ticket, RunningScript running)
    {
        BeforeIssueCancelV2HookForTests?.Invoke();

        // Claim cancel under TerminalGate before killing so a concurrent natural exit cannot
        // persist first and leave CancelRequested=true with V2CancelWins=false.
        if (!TryMarkCancelRequested(running)) return;

        _cancellationRegistry.Cancel(ticket);
        running.V2CancelIssued = true;

        AfterCancelFlaggedHookForTests?.Invoke();

        try
        {
            if (StopProcessForTests is { } stop)
                stop(running.Process);
            else
                running.Process.Kill(entireProcessTree: true);

            if (!running.Process.HasExited)
                running.Process.WaitForExit(TimeSpan.FromSeconds(5));

            AwaitOutputDrained(running);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to kill process for ticket {TicketId}", ticket.TaskId);
        }
    }

    private ScriptStatusResponseV2 CancelRunningV2(ScriptTicket ticket, long lastLogSequence, RunningScript running)
    {
        if (running.V2CancelIssued && !running.V2Canceled)
        {
            running.V2Canceled = true;
            FinalizeState(running, ScriptExitCodes.Canceled);
            running.IsolationHandle?.Dispose();
        }

        return BuildStatusV2(ticket, running, lastLogSequence, drain: false);
    }

    public CompleteScriptResponseV2 CompleteScript(CompleteScriptCommandV2 command)
    {
        var ticket = command.Ticket;

        if (_scripts.TryGetValue(ticket.TaskId, out var live)) AwaitExitAndOutputV2(live);

        lock (_ticketLocks.For(ticket.TaskId))
        {
            // Flag first for the same reason as GetStatus: a Start finishing between the _scripts and _startsInFlight reads must not look absent.
            var startInFlight = _startsInFlight.ContainsKey(ticket.TaskId);

            CompleteStateLookupHookForTests?.Invoke();

            if (_scripts.TryGetValue(ticket.TaskId, out var running))
            {
                if (!running.V2CancelWins && !CanCompleteTrackedScript(running))
                    return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, command.LastLogSequence));

                RecordLocalProcessGroupExit(running);
                _scripts.TryRemove(ticket.TaskId, out _);
                return CompleteRunningV2(ticket, command.LastLogSequence, running);
            }

            if (startInFlight) return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, command.LastLogSequence));

            return CompleteNotRunningV2(ticket, command.LastLogSequence);
        }
    }

    // A released ticket already ran: a delayed or duplicate Start answers with its recorded result instead of running it again.
    private bool TryReadTombstoneStatusV2(ScriptTicket ticket, out ScriptStatusResponseV2? status)
    {
        var tombstone = _tombstones.TryRead(ticket.TaskId);

        status = tombstone != null ? ScriptV2Mapping.FromTombstone(ticket, tombstone, 0) : null;

        return status != null;
    }

    // The ONE place the bounded output drain is done for a ticket that is about to be handled under its lock: the lock is one
    // of 64 shared stripes, so the drain (up to the drain budget while a background child holds stdout) must come first.
    // Under the lock BuildStatusV2 runs with drain:false, so a script that exits after this call is reported as still
    // running until the next poll instead of stalling every ticket in the stripe.
    private void DrainOutputOutsideTicketLock(ScriptTicket ticket)
    {
        if (_scripts.TryGetValue(ticket.TaskId, out var running) && HasExecutionExited(running)) AwaitOutputDrained(running);

        AfterPreLockDrainHookForTests?.Invoke();
    }

    private bool TryBuildStatusV2(ScriptTicket ticket, long lastLogSequence, out ScriptStatusResponseV2? status, bool drain = true)
    {
        if (_scripts.TryGetValue(ticket.TaskId, out var running))
        {
            status = BuildStatusV2(ticket, running, lastLogSequence, drain);
            return true;
        }

        return TryBuildPersistedStatusV2(ticket, lastLogSequence, out status);
    }

    private ScriptStatusResponseV2 BuildStatusV2(ScriptTicket ticket, RunningScript running, long lastLogSequence, bool drain = true)
    {
        // Read before draining: see BuildStatus.
        var exited = drain ? HasExecutionExited(running) : running.ExitConfirmed;

        if (drain && exited) PersistNaturalExit(running);

        // Without a drain, "exited" is only trustworthy once the output is complete; otherwise the final lines could be missing from a Complete.
        if (!drain && !running.OutputDrained) exited = false;

        var (logs, next) = ReadLogsAndCursor(running, lastLogSequence - 1);

        StatusLogsReadHookForTests?.Invoke();

        if (running.V2CancelWins) return ScriptV2Mapping.Completed(ticket, ScriptExitCodes.Canceled, logs, next);
        if (running.CancelRequested) return ScriptV2Mapping.Running(ticket, logs, next);

        return exited
            ? ScriptV2Mapping.Completed(ticket, running.Process.ExitCode, logs, next)
            : ScriptV2Mapping.Running(ticket, logs, next);
    }

    private bool TryBuildPersistedStatusV2(ScriptTicket ticket, long lastLogSequence, out ScriptStatusResponseV2? status)
    {
        status = null;

        var workDir = ResolveWorkDir(ticket.TaskId);
        var store = _stateStoreFactory.Create(workDir);

        if (!store.Exists()) return false;

        if (!TryLoadState(store, out var state))
        {
            status = ScriptV2Mapping.Lost(ticket, new List<ProcessOutput>(), lastLogSequence);
            return true;
        }

        if (state.Progress == ScriptProgress.Pending) return false;

        var (logs, derivedNext) = ReadLogsAndCursor(Path.Combine(workDir, "output.log"), lastLogSequence - 1);

        status = ClassifyPersistedState(ticket, state, logs, derivedNext);
        return true;
    }

    private ScriptStatusResponseV2 ClassifyPersistedState(ScriptTicket ticket, ScriptState state, List<ProcessOutput> logs, long derivedNext)
    {
        if (state.IsComplete())
        {
            var finalNext = state.NextLogSequence > 0 ? state.NextLogSequence : derivedNext;

            if (NeedsLocalExitProof(ticket))
                return ScriptV2Mapping.Running(ticket, logs, finalNext);

            return state.ExitCode is { } code
                ? ScriptV2Mapping.Completed(ticket, code, logs, finalNext)
                : ScriptV2Mapping.Lost(ticket, logs, finalNext);
        }

        if (_startsInFlight.ContainsKey(ticket.TaskId)) return ScriptV2Mapping.Pending(ticket, derivedNext);
        if (NeedsLocalExitProof(ticket)) return ScriptV2Mapping.Running(ticket, logs, derivedNext);

        return IsRecordedProcessAlive(state)
            ? ScriptV2Mapping.Running(ticket, logs, derivedNext)
            : ScriptV2Mapping.Lost(ticket, logs, derivedNext);
    }

    private static bool IsRecordedProcessAlive(ScriptState state)
        => state.ProcessId is > 0 && IsSameProcessAlive(state.ProcessId.Value, state.ProcessStartedAt);

    private static bool TryLoadState(IScriptStateStore store, out ScriptState state)
    {
        try
        {
            state = store.Load();
            return true;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Script state at {WorkDir} is unreadable; reporting the result as lost", store.WorkspacePath);
            state = new ScriptState();
            return false;
        }
    }

    internal Action? AfterCancelFlaggedHookForTests { get; set; }

    // Outside the ticket lock: lets a finishing script exit and its output drain (both bounded) before the lock is taken.
    private static void AwaitExitAndOutputV2(RunningScript running)
    {
        if (running.CancelRequested) return;

        try
        {
            if (!running.Process.HasExited)
                // The Linux supervisor waits for all descendants. A Complete
                // racing a long-lived child should return NotYetComplete promptly.
                running.Process.WaitForExit(TimeSpan.FromSeconds(running.LinuxSupervisor == null ? 30 : 1));

            if (HasExecutionExited(running)) AwaitOutputDrained(running);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Skipped pre-complete wait for {WorkDir}: process already released", running.WorkDir);
        }
    }

    private CompleteScriptResponseV2 CompleteRunningV2(ScriptTicket ticket, long lastLogSequence, RunningScript running)
    {
        var v1 = CompleteRunning(ticket, lastLogSequence, running,
            code => TryWriteTombstone(ticket, ScriptStateV2.Completed, code),
            overrideExitCode: running.V2CancelWins ? ScriptExitCodes.Canceled : null);

        _cancellationRegistry.Cleanup(ticket);

        return ScriptV2Mapping.Released(ScriptV2Mapping.FromV1Terminal(v1));
    }

    private CompleteScriptResponseV2 CompleteNotRunningV2(ScriptTicket ticket, long lastLogSequence)
    {
        if (_ticketLedger.IsStartFenced(ticket.TaskId)) return ScriptV2Mapping.AlreadyReleased(ticket);
        if (NeedsLocalExitProof(ticket))
            return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, lastLogSequence));
        if (TryBuildPersistedStatusV2(ticket, lastLogSequence, out var persisted)) return ReleasePersistedV2(ticket, persisted!);

        return _tombstones.TryRead(ticket.TaskId) != null ? ScriptV2Mapping.AlreadyReleased(ticket) : ScriptV2Mapping.NotKnown(ticket);
    }

    private CompleteScriptResponseV2 ReleasePersistedV2(ScriptTicket ticket, ScriptStatusResponseV2 persisted)
    {
        if (persisted.State is ScriptStateV2.Running or ScriptStateV2.Pending) return ScriptV2Mapping.NotYetComplete(persisted);
        if (NeedsLocalExitProof(ticket))
            return ScriptV2Mapping.NotYetComplete(ScriptV2Mapping.Pending(ticket, persisted.NextLogSequence));

        // Without a durable tombstone the persisted state is the only record of the result: keep it (a repeated Complete retries).
        if (TryWriteTombstone(ticket, persisted.State, persisted.ExitCode))
        {
            if (persisted.State == ScriptStateV2.Completed)
                _ticketLedger.ClearLaunchIntent(ticket.TaskId, preserveLocalExitProof: true);
            CleanupWorkDir(ResolveWorkDir(ticket.TaskId));
        }
        else
            StateOnlyWorkspace.Scrub(ResolveWorkDir(ticket.TaskId));

        _cancellationRegistry.Cleanup(ticket);

        return ScriptV2Mapping.Released(persisted);
    }

    // A released ticket is answered from its tombstone; Unknown therefore means never seen or expired from retention.
    private ScriptStatusResponseV2 ReadReleasedStatusV2(ScriptTicket ticket, long lastLogSequence)
    {
        var tombstone = _tombstones.TryRead(ticket.TaskId);

        return tombstone != null
            ? ScriptV2Mapping.FromTombstone(ticket, tombstone, lastLogSequence)
            : ScriptV2Mapping.Unknown(ticket, lastLogSequence);
    }

    private bool TryWriteTombstone(ScriptTicket ticket, ScriptStateV2 state, int exitCode)
        => _tombstones.TryWrite(new ScriptTombstone(ticket.TaskId, state, exitCode, DateTimeOffset.UtcNow));
}
