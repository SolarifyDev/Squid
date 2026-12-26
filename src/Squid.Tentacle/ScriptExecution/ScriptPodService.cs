using System.Collections.Concurrent;
using k8s.Models;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Serilog;
using Squid.Tentacle.Abstractions;
using Squid.Tentacle.Health;
using Squid.Tentacle.ScriptExecution.State;
using Squid.Tentacle.ScriptExecution.V2;

namespace Squid.Tentacle.ScriptExecution;

public partial class ScriptPodService : IScriptService, ITentacleScriptBackend, IGracefulShutdownAware, IRunningScriptReporter
{
    public bool IsRunningScript(string ticketId)
    {
        if (string.IsNullOrEmpty(ticketId)) return false;

        // In the direction a ticket moves (pending -> in flight -> tracked): a script whose pod is still being created is running too.
        return IsQueuedOrLaunching(ticketId) || _scripts.ContainsKey(ticketId);
    }


    private readonly TentacleSettings _tentacleSettings;
    private readonly KubernetesSettings _kubernetesSettings;
    private readonly KubernetesPodManager _podManager;
    private readonly ScriptTombstoneStore _ticketLedger;
    private readonly IKubernetesPodOperations? _podOps;
    private readonly ScriptKeySecrets _keySecrets;
    private readonly ConcurrentDictionary<string, ScriptPodContext> _scripts = new();
    private readonly ConcurrentDictionary<string, (ScriptStatusResponse Response, DateTimeOffset CreatedAt)> _terminalResults = new();

    // Tickets whose injected terminal result means "the agent lost track of this script" (V2 reports ResultLost, not a real exit code).
    private readonly ConcurrentDictionary<string, byte> _lostResults = new();
    // Normal-deployment tickets already settled via best-effort cancel (so repeated CancelScript returns immediately without entering strict pod-stop verification).
    private readonly ConcurrentDictionary<string, byte> _bestEffortCanceled = new();

    // Tickets being launched right now (a V1/V2 Start, or a queued script leaving the pending queue), from the claim until the launch ends.
    private readonly ConcurrentDictionary<string, bool> _startsInFlight = new();
    // Cancels that met a ticket mid-launch: the launcher honours them once its pod is tracked, so a Cancel is never lost.
    private readonly ConcurrentDictionary<string, byte> _cancelRequests = new();
    private readonly ConcurrentDictionary<string, byte> _podStopsInProgress = new();
    private readonly ConcurrentDictionary<string, byte> _podStopsRequested = new();
    private readonly ConcurrentDictionary<string, IDisposable> _mutexLocks = new();
    private readonly ConcurrentDictionary<string, PendingScript> _pendingScripts = new();
    private readonly ScriptIsolationMutex _isolationMutex = new();
    private readonly TimeSpan _mutexTimeout;
    private int _pendingCount;
    private volatile bool _draining;

    internal static readonly TimeSpan DefaultMissingPodGracePeriod = TimeSpan.FromSeconds(30);
    internal TimeSpan MissingPodGracePeriod { get; set; } = DefaultMissingPodGracePeriod;
    internal Func<DateTimeOffset> ClockForTests { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>Test-only: runs after a Cancel saw the ticket launching and before it records its cancel request.</summary>
    internal Action? BeforeCancelRequestRecordedHookForTests { get; set; }

    /// <summary>Test-only: runs in Start once the ticket is known to be new, before it is launched or queued.</summary>
    internal Action? StartAdmissionHookForTests { get; set; }

    /// <summary>Test-only: runs in Start after the ticket lock is released, once the start was rejected, queued or claimed for launch.</summary>
    internal Action? AfterStartDecisionHookForTests { get; set; }

    internal bool HasCancelRequestForTests(string ticketId) => _cancelRequests.ContainsKey(ticketId);

    public record PendingScript(StartScriptCommand Command, DateTimeOffset EnqueuedAt);

    public ScriptPodService(
        TentacleSettings tentacleSettings,
        KubernetesSettings kubernetesSettings,
        KubernetesPodManager podManager,
        IKubernetesPodOperations? podOps = null)
    {
        _tentacleSettings = tentacleSettings;
        _kubernetesSettings = kubernetesSettings;
        _podManager = podManager;
        _ticketLedger = ScriptTombstoneStore.ForWorkspace(tentacleSettings.WorkspacePath);
        _podOps = podOps;
        _keySecrets = new ScriptKeySecrets(podOps, kubernetesSettings.TentacleNamespace);
        _mutexTimeout = TimeSpan.FromMinutes(kubernetesSettings.IsolationMutexTimeoutMinutes);
    }

    public ScriptStatusResponse StartScript(StartScriptCommand command)
    {
        if (command.ScriptTicket == null)
            throw new ArgumentException("StartScriptCommand.ScriptTicket is required for idempotent execution", nameof(command));

        return StartOnce(command, () => TryPeekStatusV1(command.ScriptTicket), started => started);
    }

    private enum StartAdmission { Launch, Queued, Rejected }

    /// <summary>
    /// The one start path for V1 and V2. Under the ticket lock a new ticket is either rejected, queued, or claimed for launch (in flight, owning its
    /// isolation mutex) — so a Cancel of it, which claims under the same lock, finds it queued or launching, never in between. The launch itself
    /// (pod creation) runs outside the lock, see <see cref="LaunchClaimed"/>.
    /// </summary>
    private T StartOnce<T>(StartScriptCommand command, Func<T?> peekKnown, Func<ScriptStatusResponse, T> map) where T : class
    {
        if (!ScriptTombstoneStore.IsValidTicketId(command.ScriptTicket.TaskId))
            throw new ArgumentException("Invalid script ticket.", nameof(command));

        StartAdmission admission;
        ScriptStatusResponse? rejection;

        lock (_ticketLocks.For(command.ScriptTicket.TaskId))
        {
            if (_ticketLedger.IsStartFenced(command.ScriptTicket.TaskId))
                return map(ConfirmedPodStop(command.ScriptTicket, 0));

            if (_podStopsInProgress.ContainsKey(command.ScriptTicket.TaskId))
                return map(PendingPodStop(command.ScriptTicket, 0));

            var known = peekKnown();

            if (known != null) return known;

            if (_ticketLedger.HasLaunchIntent(command.ScriptTicket.TaskId))
                return map(PendingPodStop(command.ScriptTicket, 0));

            StartAdmissionHookForTests?.Invoke();

            admission = Admit(command, out rejection);
        }

        AfterStartDecisionHookForTests?.Invoke();

        return map(admission switch
        {
            StartAdmission.Launch => LaunchFromStart(command),
            StartAdmission.Queued => AnnounceQueued(command),
            _ => rejection!
        });
    }

    // Under the ticket lock. In memory (terminal, tracked, queued or launching) answers from memory; otherwise a pod a previous agent run
    // launched and persisted (Starting excluded) answers from disk instead of being launched again.
    private ScriptStatusResponse? TryPeekStatusV1(ScriptTicket ticket)
    {
        var ticketId = ticket.TaskId;

        if (_terminalResults.TryGetValue(ticketId, out var terminal)) return terminal.Response;

        if (_scripts.TryGetValue(ticketId, out var existing))
        {
            Log.Information("Reusing in-memory script context for ticket {TicketId}", ticketId);
            return new ScriptStatusResponse(ticket, ProcessState.Running, 0, new List<ProcessOutput>(), existing.LogSequence);
        }

        if (IsQueuedOrLaunching(ticketId)) return new ScriptStatusResponse(ticket, ProcessState.Pending, 0, new List<ProcessOutput>(), 0);

        var persisted = TryBuildStatusFromPersistedState(ticket, WorkspaceFor(ticketId));

        if (persisted != null) Log.Information("Redelivered StartScript for ticket {TicketId} — returning persisted state", ticketId);

        return persisted;
    }

    // Under the ticket lock: no I/O beyond the in-memory queue and mutex.
    private StartAdmission Admit(StartScriptCommand command, out ScriptStatusResponse? rejection)
    {
        var ticketId = command.ScriptTicket.TaskId;

        rejection = null;

        if (_draining)
        {
            rejection = Reject(ticketId, "Script rejected: Tentacle is shutting down");
            return StartAdmission.Rejected;
        }

        if (_isolationMutex.TryAcquire(command, out var mutexLock))
        {
            ClaimForLaunch(ticketId, mutexLock!, command.RequireProcessTreeStop);
            return StartAdmission.Launch;
        }

        if (TryEnqueue(command)) return StartAdmission.Queued;

        rejection = Reject(ticketId, $"Script rejected: pending queue full ({_kubernetesSettings.MaxPendingScripts} scripts waiting)");
        TentacleMetrics.ScriptRejected();

        return StartAdmission.Rejected;
    }

    private bool TryEnqueue(StartScriptCommand command)
    {
        if (Interlocked.Increment(ref _pendingCount) > _kubernetesSettings.MaxPendingScripts)
        {
            Interlocked.Decrement(ref _pendingCount);
            Log.Warning("Pending script queue full ({Max}), rejecting ticket {TicketId}", _kubernetesSettings.MaxPendingScripts, command.ScriptTicket.TaskId);
            return false;
        }

        _pendingScripts[command.ScriptTicket.TaskId] = new PendingScript(command, DateTimeOffset.UtcNow);

        return true;
    }

    private ScriptStatusResponse Reject(string ticketId, string message)
    {
        InjectTerminalResult(ticketId, ScriptExitCodes.Fatal, new List<ProcessOutput> { new(ProcessOutputSource.StdErr, message) });

        return _terminalResults[ticketId].Response;
    }

    private ScriptStatusResponse AnnounceQueued(StartScriptCommand command)
    {
        PersistPendingSecret(command.ScriptTicket.TaskId, command);
        RemovePendingSecretUnlessQueued(command.ScriptTicket.TaskId);
        TentacleMetrics.ScriptQueued();
        Log.Information("Queued script for ticket {TicketId}, waiting for isolation mutex", command.ScriptTicket.TaskId);

        return new ScriptStatusResponse(command.ScriptTicket, ProcessState.Pending, 0, new List<ProcessOutput>(), 0);
    }

    // The Secret is written after the ticket lock is released, so the ticket may have left the queue first and whoever took it out found no
    // Secret to delete. Every exit from the queue removes the ticket before it deletes the Secret: a ticket still queued here is deleted later.
    private void RemovePendingSecretUnlessQueued(string ticketId)
    {
        if (!_pendingScripts.ContainsKey(ticketId)) RemovePendingSecret(ticketId);
    }

    // The ticket is in flight and owns the isolation mutex from here until LaunchClaimed ends the launch.
    private void ClaimForLaunch(string ticketId, IDisposable mutexLock, bool strictStart)
    {
        _mutexLocks[ticketId] = mutexLock;
        _startsInFlight[ticketId] = strictStart;
    }

    // A launch that did not leave a running pod (failed, or cancelled as it launched) freed the mutex: a queued script may now start.
    private ScriptStatusResponse LaunchFromStart(StartScriptCommand command)
    {
        var launched = LaunchClaimed(command);

        if (launched.State != ProcessState.Running) ProcessPendingScripts();

        return launched;
    }

    /// <summary>
    /// The one launch path (V1 Start, V2 Start, a script leaving the pending queue). On entry the ticket is in flight and owns its isolation mutex;
    /// on exit it is no longer in flight and is either running, cancelled (a Cancel that met the launch, its mutex released) or failed (Fatal result,
    /// its mutex released). Only this launcher releases the mutex while the ticket is in flight: a Cancel meeting it hands the cancel over instead.
    /// </summary>
    private ScriptStatusResponse LaunchClaimed(StartScriptCommand command)
    {
        var ticketId = command.ScriptTicket.TaskId;

        try
        {
            if (!LaunchScript(ticketId, command)) return CancelledLaunchResult(command.ScriptTicket);

            return new ScriptStatusResponse(command.ScriptTicket, ProcessState.Running, 0, new List<ProcessOutput>(), 0);
        }
        catch (Exception ex)
        {
            if (_ticketLedger.HasLaunchIntent(ticketId) && (IsUncertainPodCreate(ex)
                || _ticketLedger.HasPodActivationIntent(ticketId) || _scripts.ContainsKey(ticketId)))
            {
                // The API may have accepted Create. Keep the workspace and
                // isolation lock until cancellation can determine what happened.
                _podStopsRequested[ticketId] = 0;
                Log.Warning(ex, "Pod launch outcome is unknown for ticket {TicketId}; keeping its workspace and isolation", ticketId);
                return PendingPodStop(command.ScriptTicket, 0);
            }

            return FailLaunch(ticketId, ex);
        }
        finally
        {
            _startsInFlight.TryRemove(ticketId, out _);
            DropUnhonouredCancelRequest(ticketId);
        }
    }

    // The launcher published the Canceled result when it cancelled its pod; a Complete may have consumed it since.
    private ScriptStatusResponse CancelledLaunchResult(ScriptTicket ticket)
        => _terminalResults.TryGetValue(ticket.TaskId, out var cancelled) ? cancelled.Response : CompletedResponse(ticket, ScriptExitCodes.Canceled);

    // The Fatal result is published while the ticket is still in flight, so a lock-free reader never finds it in neither place.
    private ScriptStatusResponse FailLaunch(string ticketId, Exception ex)
    {
        Log.Error(ex, "Failed to launch script for ticket {TicketId}", ticketId);

        var failed = Reject(ticketId, ex.Message);

        ReleaseLaunchMutex(ticketId);

        return failed;
    }

    private void ReleaseLaunchMutex(string ticketId)
    {
        if (_mutexLocks.TryRemove(ticketId, out var lockHandle))
            lockHandle.Dispose();
    }

    private static bool IsUncertainPodCreate(Exception ex)
        => ex is HttpRequestException or TimeoutException or OperationCanceledException or IOException
            || (ex is k8s.Autorest.HttpOperationException http &&
                (http.Response == null || (int)http.Response.StatusCode >= 500 ||
                    http.Response.StatusCode is System.Net.HttpStatusCode.Conflict
                        or System.Net.HttpStatusCode.RequestTimeout or System.Net.HttpStatusCode.TooManyRequests));

    /// <summary>Returns false when a Cancel that met the launch was honoured: the pod is gone, the Canceled result is injected and the isolation mutex released.</summary>
    private bool LaunchScript(string ticketId, StartScriptCommand command)
    {
        DiskSpaceChecker.EnsureDiskHasEnoughFreeSpace(_tentacleSettings.WorkspacePath);

        var eosMarkerToken = EosMarker.GenerateMarkerToken();
        var wrappedCommand = WrapCommandWithEosMarker(command, eosMarkerToken);

        var workDir = PrepareWorkspace(ticketId, wrappedCommand);
        var password = SensitivePasswordOf(wrappedCommand);

        // Persist generic "Starting" state before pod creation so a crash
        // between CreatePod and the in-memory _scripts insert leaves a
        // durable breadcrumb. ScriptRecoveryService reads it on restart;
        // GetStatus falls back to it via TryBuildStatusFromPersistedState.
        PersistStartingState(ticketId, workDir);

        try
        {
            // Script pod always created in agent namespace — PVC, ServiceAccount, and
            // ImagePullSecrets are namespace-scoped and only exist in the agent namespace.
            // TargetNamespace is for kubectl context wrapping (handled by the intent renderer).
            var requireStrictStop = command.RequireProcessTreeStop;
            WriteStateFile(workDir, ticketId, KubernetesPodManager.GetScriptPodName(ticketId), eosMarkerToken, command, launchPending: true);
            var keySecretName = _keySecrets.TryUpsert(ticketId, password);
            var podName = _podManager.CreatePod(
                ticketId,
                targetNamespace: null,
                additionalLabels: command.Labels,
                ledger: requireStrictStop ? _ticketLedger : null,
                keySecretName: keySecretName,
                onPodAvailable: pod => OwnKeySecretByPod(ticketId, password, pod, keySecretName));
            RemovePendingSecret(ticketId);
            OwnKeySecretByPod(ticketId, password, podName, keySecretName);

            var ctx = new ScriptPodContext(ticketId, podName, workDir, eosMarkerToken)
            {
                RequireProcessTreeStop = requireStrictStop
            };
            ctx.SensitiveValues = SensitiveVariableDecryptor.ExtractSensitiveValues(workDir, password);
            _scripts[ticketId] = ctx;
            TentacleMetrics.ScriptStarted();
            StartLogStream(ctx);

            WriteStateFile(workDir, ticketId, podName, eosMarkerToken, command);
            PersistRunningState(ticketId, workDir);

            Log.Information("Started script pod {PodName} for ticket {TicketId}", podName, ticketId);

            var cancelled = HonourCancelRequestedDuringLaunch(ticketId);

            AfterHonourCheckHookForTests?.Invoke();

            return !cancelled;
        }
        catch (Exception ex) when ((!_ticketLedger.HasLaunchIntent(ticketId)
            || (!IsUncertainPodCreate(ex) && !_ticketLedger.HasPodActivationIntent(ticketId)))
            && !_scripts.ContainsKey(ticketId))
        {
            _ticketLedger.ClearLaunchIntent(ticketId);
            RemovePendingSecret(ticketId);
            _keySecrets.Delete(ticketId);
            DeletePersistedStateIfAny(workDir);
            CleanupWorkspace(workDir);
            throw;
        }
    }

    // Checked AFTER the pod is tracked: a Cancel records its request before it re-reads the tracked set, so either it sees the pod
    // and cancels it itself, or this check sees the request. Whoever removes the request owns the cancellation.
    private bool HonourCancelRequestedDuringLaunch(string ticketId)
    {
        if (!_cancelRequests.TryRemove(ticketId, out _)) return false;

        Log.Information("Cancel requested while ticket {TicketId} was launching, cancelling its pod", ticketId);

        return CancelPodScript(new ScriptTicket(ticketId), 0, processQueue: false).State == ProcessState.Complete;
    }

    /// <summary>Test-only: runs in the launcher after it checked for a cancel request, with the pod tracked, before the launch is reported finished.</summary>
    internal Action? AfterHonourCheckHookForTests { get; set; }

    /// <summary>Test-only: runs after a Cancel recorded its request and before it arbitrates ownership of it.</summary>
    internal Action? AfterCancelRequestRecordedHookForTests { get; set; }

    // Called once the ticket is no longer in-flight. A request is only ever discarded when no pod was launched (a failed launch): with a pod
    // tracked, the request is either already consumed by the launcher's check or belongs to the Cancel that recorded it, which cancels the pod itself.
    private void DropUnhonouredCancelRequest(string ticketId)
    {
        if (!_scripts.ContainsKey(ticketId)) _cancelRequests.TryRemove(ticketId, out _);
    }

    /// <summary>
    /// A ticket mid-launch has no pod to cancel yet: record the request for the launcher. Returns true when the launcher took it over; false when the
    /// pod is already tracked (the caller cancels it) or the launch already ended (nothing left to cancel).
    /// </summary>
    private bool TryHandCancelToLauncher(string ticketId, out bool strictStart)
    {
        if (!_startsInFlight.TryGetValue(ticketId, out strictStart)) return false;

        BeforeCancelRequestRecordedHookForTests?.Invoke();

        _cancelRequests[ticketId] = 0;

        AfterCancelRequestRecordedHookForTests?.Invoke();

        if (_scripts.ContainsKey(ticketId)) return !_cancelRequests.TryRemove(ticketId, out _);

        if (_startsInFlight.ContainsKey(ticketId)) return true;

        _cancelRequests.TryRemove(ticketId, out _);

        return false;
    }

    private static void WriteStateFile(string workDir, string ticketId, string podName, string eosMarkerToken,
        StartScriptCommand command, bool launchPending = false)
    {
        try
        {
            ScriptStateFile.Write(workDir, new ScriptStateFile
            {
                TicketId = ticketId,
                PodName = podName,
                EosMarkerToken = eosMarkerToken,
                Isolation = command.Isolation.ToString(),
                IsolationMutexName = command.IsolationMutexName,
                LaunchPending = launchPending,
                RequireProcessTreeStop = command.RequireProcessTreeStop,
                CreatedAt = DateTimeOffset.UtcNow
            });
        }
        catch (Exception ex) when (!launchPending)
        {
            Log.Warning(ex, "Failed to write state file for ticket {TicketId}", ticketId);
        }
    }

    private static StartScriptCommand WrapCommandWithEosMarker(StartScriptCommand command, string eosMarkerToken)
    {
        var wrappedBody = EosMarker.WrapScript(command.ScriptBody, eosMarkerToken);

        return new StartScriptCommand(
            command.ScriptTicket,
            wrappedBody,
            command.Isolation,
            command.ScriptIsolationMutexTimeout,
            command.IsolationMutexName,
            command.Arguments,
            command.TaskId,
            command.DurationToWaitForScriptToFinish,
            command.Files.ToArray())
        {
            TargetNamespace = command.TargetNamespace,
            RequireProcessTreeStop = command.RequireProcessTreeStop,
            Labels = command.Labels
        };
    }

    public ScriptStatusResponse GetStatus(ScriptStatusRequest request)
    {
        var ticketId = request.Ticket.TaskId;

        // Read in the direction a ticket moves (pending -> in flight -> tracked -> terminal): a transition publishes the next set before it leaves
        // the previous one, so a read in this order cannot miss a ticket that moves while we look. Terminal then wins over the stale entry.
        _pendingScripts.TryGetValue(ticketId, out var pending);
        var launching = IsQueuedOrLaunching(ticketId);
        var tracked = _scripts.TryGetValue(ticketId, out var ctx);

        StatusSnapshotHookForTests?.Invoke();

        if (_terminalResults.TryGetValue(ticketId, out var terminal))
            return terminal.Response;

        if (_podStopsRequested.ContainsKey(ticketId) || _podStopsInProgress.ContainsKey(ticketId))
            return PendingPodStop(request.Ticket, request.LastLogSequence);
        if (_ticketLedger.IsStartFenced(ticketId)) return ConfirmedPodStop(request.Ticket, request.LastLogSequence);

        if (pending != null) return BuildPendingStatus(request, pending);

        if (!tracked) return launching ? LaunchingStatus(request.Ticket, request.LastLogSequence) : CompletedResponse(request.Ticket, ScriptExitCodes.UnknownResult);

        var status = BuildActiveStatus(request, ctx!);

        // Isolation protects the running pod only: once the pod is done the lock is free even if CompleteScript never
        // arrives. Idempotent (TryRemove), so the later Complete/Cancel release is a no-op.
        if (status.State == ProcessState.Complete)
        {
            if (!status.StopConfirmed && !CanCompletePod(ctx!))
                return new ScriptStatusResponse(request.Ticket, ProcessState.Running, 0, status.Logs, status.NextLogSequence);

            if (!TryReleaseMutexForTicket(ticketId)) return PendingPodStop(request.Ticket, request.LastLogSequence);
        }

        return status;
    }

    // A script whose pod is still being created is running: answering Complete would make the server complete (and forget) it.
    private static ScriptStatusResponse LaunchingStatus(ScriptTicket ticket, long lastLogSequence)
        => new(ticket, ProcessState.Running, 0, new List<ProcessOutput>(), lastLogSequence);

    private ScriptStatusResponse BuildPendingStatus(ScriptStatusRequest request, PendingScript pending)
    {
        var age = DateTimeOffset.UtcNow - pending.EnqueuedAt;

        if (age > _mutexTimeout && TryExpirePending(request.Ticket.TaskId, pending, age))
            return _terminalResults[request.Ticket.TaskId].Response;

        var pendingLogs = request.LastLogSequence == 0
            ? new List<ProcessOutput> { new(ProcessOutputSource.StdOut, "Waiting for isolation mutex...") }
            : new List<ProcessOutput>();

        var nextSequence = request.LastLogSequence == 0 ? 1 : request.LastLogSequence;

        return new ScriptStatusResponse(request.Ticket, ProcessState.Running, 0, pendingLogs, nextSequence);
    }

    /// <summary>Test-only: runs in V1 GetStatus after the pending and tracked reads and before the terminal read.</summary>
    internal Action? StatusSnapshotHookForTests { get; set; }

    // A queued script that waited past the isolation-mutex timeout gets its Timeout result published before it leaves the queue.
    private bool TryExpirePending(string ticketId, PendingScript pending, TimeSpan age)
    {
        var message = $"Script timed out waiting for isolation mutex after {age.TotalMinutes:F0} minutes";
        var response = BuildTerminalResponse(ticketId, ScriptExitCodes.Timeout, new List<ProcessOutput> { new(ProcessOutputSource.StdErr, message) });

        if (!PublishTerminalThenForget(_pendingScripts, ticketId, pending, response)) return false;

        Interlocked.Decrement(ref _pendingCount);
        RemovePendingSecret(ticketId);

        Log.Warning("Pending script {TicketId} timed out after {Minutes:F0}m waiting for isolation mutex", ticketId, age.TotalMinutes);

        return true;
    }

    /// <summary>
    /// Moves a ticket from <paramref name="source"/> to the terminal results WITHOUT a moment where it is in neither: the terminal result is published first and the
    /// source entry removed second, so a lock-free reader always finds the ticket somewhere (a miss reads as lost/unknown and the server fails or re-dispatches the step).
    /// Serialized through the ticket lock with every other step that takes the ticket out of pending or tracked (Start, the dequeue, Cancel, Complete);
    /// false (and nothing published) when the entry is no longer the one passed in.
    /// </summary>
    private bool PublishTerminalThenForget<TEntry>(ConcurrentDictionary<string, TEntry> source, string ticketId, TEntry entry, ScriptStatusResponse response)
    {
        lock (_ticketLocks.For(ticketId))
        {
            var published = (response, DateTimeOffset.UtcNow);

            if (_podStopsRequested.ContainsKey(ticketId) || _podStopsInProgress.ContainsKey(ticketId)) return false;
            if (!source.TryGetValue(ticketId, out var current) || !EqualityComparer<TEntry>.Default.Equals(current, entry)) return false;

            if (!_terminalResults.TryAdd(ticketId, published)) return false;

            BetweenPublishAndForgetHookForTests?.Invoke();

            // Every step that takes a ticket out of pending or tracked holds this lock, so the entry checked above is still there: a published
            // result is never retracted (a reader may already have answered with it).
            source.TryRemove(ticketId, out _);

            return true;
        }
    }

    /// <summary>Test-only: runs after a terminal result is published and before the ticket leaves its previous set.</summary>
    internal Action? BetweenPublishAndForgetHookForTests { get; set; }

    internal void TryTimeOutPendingPod(ScriptPodContext ctx, V1Pod observed, TimeSpan age)
    {
        if (ctx.PendingTimeout != null) return;
        var current = _podManager.RecheckPendingPod(observed, ctx.TicketId);
        if (current == null) return;

        var diagnostic = KubernetesPodManager.GetPodStartupDiagnostics(current);
        var message = $"Script pod {ctx.PodName} stuck in Pending for {age.TotalMinutes:F0} minutes — "
            + (diagnostic?.Message ?? "Likely cause: insufficient cluster resources, image pull failure, or unschedulable node.");
        var exitCode = diagnostic is { IsPermanent: true } ? ScriptExitCodes.PodStartupFailed : ScriptExitCodes.Timeout;

        if (!ctx.RequireProcessTreeStop)
        {
            Log.Warning("Pod {PodName} stuck in Pending for {AgeMinutes:F0}m, marking as failed (ticket {TicketId})",
                ctx.PodName, age.TotalMinutes, ctx.TicketId);
            _podManager.DeletePod(ctx.PodName, 0);
            _keySecrets.Delete(ctx.TicketId);

            var errorLog = new ProcessOutput(ProcessOutputSource.StdErr, message);
            var failed = new ScriptStatusResponse(new ScriptTicket(ctx.TicketId), ProcessState.Complete, exitCode, new List<ProcessOutput> { errorLog }, 0);
            if (PublishTerminalThenForget(_scripts, ctx.TicketId, ctx, failed))
                ReleaseMutexForTicket(ctx.TicketId);
            return;
        }

        var timeout = new PendingPodTimeout(current.Metadata.Uid, exitCode, message);

        lock (_ticketLocks.For(ctx.TicketId))
        {
            if (!_scripts.TryGetValue(ctx.TicketId, out var tracked) || tracked != ctx || ctx.PendingTimeout != null
                || _startsInFlight.ContainsKey(ctx.TicketId) || _podStopsInProgress.ContainsKey(ctx.TicketId)
                || _podStopsRequested.ContainsKey(ctx.TicketId)) return;

            _ticketLedger.RecordPendingPodTimeout(ctx.TicketId, timeout);
            _podStopsRequested[ctx.TicketId] = 0;
            ctx.PendingTimeout = timeout;
        }

        Log.Warning("{Message} (ticket {TicketId}); waiting for verified stop", message, ctx.TicketId);
        CancelPodScript(new ScriptTicket(ctx.TicketId), 0);
    }

    internal void RetryPendingPodStops()
    {
        foreach (var ticketId in _podStopsRequested.Keys)
            if (!_startsInFlight.ContainsKey(ticketId))
                CancelPodScript(new ScriptTicket(ticketId), 0);
    }

    internal PendingPodTimeout? ReadPendingPodTimeout(string ticketId) => _ticketLedger.ReadPendingPodTimeout(ticketId);

    internal bool RetireBlockedScriptPod(V1Pod pod, string ticketId)
        => _podManager.RetireBlockedScriptPod(pod, ticketId, _ticketLedger);

    internal bool RetryVerifiedPodRetirement(V1Pod pod, string ticketId)
        => !string.IsNullOrEmpty(pod.Metadata.Uid)
            && (pod.Metadata.DeletionTimestamp != null || !_ticketLedger.HasLaunchIntent(ticketId))
            && _ticketLedger.HasPodExit(ticketId, pod.Metadata.Uid)
            && _podManager.DeleteStoppedPod(pod, _kubernetesSettings.TentacleNamespace, 0);

    internal void PrunePodStopEvidence(HashSet<string> liveTickets)
    {
        liveTickets.UnionWith(_scripts.Keys);
        liveTickets.UnionWith(_startsInFlight.Keys);
        liveTickets.UnionWith(_podStopsInProgress.Keys);
        liveTickets.UnionWith(_podStopsRequested.Keys);
        _ticketLedger.PrunePodStopEvidence(liveTickets);
    }

    internal void RecoverInterruptedLaunch(string ticketId, IDisposable? mutexHandle)
    {
        if (mutexHandle != null) _mutexLocks[ticketId] = mutexHandle;
        _podStopsRequested[ticketId] = 0;
    }

    internal bool HasPendingPodStop(string ticketId) => _podStopsRequested.ContainsKey(ticketId);

    internal bool HasInterruptedLaunch(ScriptStateFile state)
        => state.LaunchPending && _ticketLedger.HasLaunchIntent(state.TicketId);

    private static ScriptStatusResponse BuildTerminalResponse(string ticketId, int exitCode, List<ProcessOutput> logs)
        => new(new ScriptTicket(ticketId), ProcessState.Complete, exitCode, logs, 0);

    private ScriptStatusResponse BuildActiveStatus(ScriptStatusRequest request, ScriptPodContext ctx)
    {
        // Read the pod's state BEFORE draining its logs: a pod that finished between the two reads would otherwise be reported
        // Complete with logs read while it was still running (missing its final lines), and a Complete poll releases the isolation mutex.
        var phase = _podManager.GetPodPhase(ctx.PodName);
        var containerTermination = _podManager.GetScriptContainerTermination(ctx.PodName);

        var logs = DrainLogs(ctx);

        // An API object can disappear before kubelet has stopped its process.
        // Leave the ticket and mutex for verified cancellation/recovery during
        // the bounded grace window, then settle cleanly if still absent (e.g.
        // externally force-deleted or created without stop-evidence finalizer).
        if (ctx.RequireProcessTreeStop && phase == KubernetesPodManager.PhaseNotFound && containerTermination == null)
        {
            var now = ClockForTests();
            ctx.FirstNotFoundAt ??= now;

            if (now - ctx.FirstNotFoundAt.Value >= MissingPodGracePeriod
                && _podManager.ConfirmNoPodForTicket(ctx.TicketId))
            {
                Log.Warning("Script pod {PodName} for ticket {TicketId} has been missing (404 NotFound) for {ElapsedSeconds:F0}s — settling as PodNotFound",
                    ctx.PodName, ctx.TicketId, (now - ctx.FirstNotFoundAt.Value).TotalSeconds);
                logs.Add(new ProcessOutput(ProcessOutputSource.StdErr,
                    $"Script pod {ctx.PodName} was not found in the Kubernetes API (externally deleted or evicted)."));
                ctx.ReadyForCompletion = true;
                return new ScriptStatusResponse(request.Ticket, ProcessState.Complete, ScriptExitCodes.PodNotFound, logs, ctx.LogSequence);
            }

            return new ScriptStatusResponse(request.Ticket, ProcessState.Pending, 0, logs, ctx.LogSequence);
        }

        ctx.FirstNotFoundAt = null;

        if (ctx.EosDetected)
            return new ScriptStatusResponse(request.Ticket, ProcessState.Complete, ctx.EosExitCode, logs, ctx.LogSequence);

        var state = containerTermination != null
            ? ProcessState.Complete
            : MapPhaseToState(phase);

        var exitCode = containerTermination?.ExitCode
            ?? (state == ProcessState.Complete ? _podManager.GetPodExitCode(ctx.PodName) : 0);

        if (containerTermination != null && containerTermination.ExitCode != 0)
        {
            var diagnostic = _podManager.GetContainerDiagnostics(ctx.PodName);

            if (diagnostic != null)
                logs.Insert(0, new ProcessOutput(ProcessOutputSource.StdErr, diagnostic));
        }

        if (state == ProcessState.Running)
        {
            var startupDiag = _podManager.GetPodStartupDiagnostics(ctx.PodName);

            if (startupDiag != null)
            {
                if (startupDiag.IsPermanent)
                {
                    var failureMessage = $"Pod startup failed — {startupDiag.Message}";
                    if (ctx.RequireProcessTreeStop)
                    {
                        var podUid = _podManager.TryGetPodUid(ctx.PodName);
                        if (string.IsNullOrEmpty(podUid))
                            return new ScriptStatusResponse(request.Ticket, ProcessState.Running, 0, logs, ctx.LogSequence);

                        var timeout = new PendingPodTimeout(podUid, ScriptExitCodes.PodStartupFailed, failureMessage);
                        lock (_ticketLocks.For(ctx.TicketId))
                        {
                            if (_scripts.TryGetValue(ctx.TicketId, out var tracked) && tracked == ctx && ctx.PendingTimeout == null
                                && !_startsInFlight.ContainsKey(ctx.TicketId) && !_podStopsInProgress.ContainsKey(ctx.TicketId)
                                && !_podStopsRequested.ContainsKey(ctx.TicketId))
                            {
                                _ticketLedger.RecordPendingPodTimeout(ctx.TicketId, timeout);
                                _podStopsRequested[ctx.TicketId] = 0;
                                ctx.PendingTimeout = timeout;
                            }
                        }

                        var stopped = CancelPodScript(request.Ticket, request.LastLogSequence);
                        if (stopped.State == ProcessState.Complete) return stopped;
                        return new ScriptStatusResponse(request.Ticket, ProcessState.Running, 0, logs, ctx.LogSequence);
                    }

                    logs.Insert(0, new ProcessOutput(ProcessOutputSource.StdErr, failureMessage));

                    return new ScriptStatusResponse(request.Ticket, ProcessState.Complete, ScriptExitCodes.PodStartupFailed, logs, ctx.LogSequence);
                }

                logs.Add(new ProcessOutput(ProcessOutputSource.StdErr, $"[K8s Warning] {startupDiag.Message}"));
            }
        }

        if (phase is "Succeeded" or "Failed" && ctx.LogTruncationDetected && !ctx.EosDetected)
        {
            logs.Insert(0, new ProcessOutput(ProcessOutputSource.StdErr,
                "Log rotation detected — script output may be incomplete. Exit code determined from pod phase."));
        }

        return new ScriptStatusResponse(request.Ticket, state, exitCode, logs, ctx.LogSequence);
    }

    // Check outside the ticket lock. A terminal phase, an EOS line or a Complete RPC can
    // arrive while the node is disconnected and the script is still running.
    private bool CanCompletePod(ScriptPodContext ctx)
    {
        if (!ctx.RequireProcessTreeStop || ctx.ReadyForCompletion) return true;
        if (!_podManager.TryRecordStoppedPodByName(ctx.TicketId, ctx.PodName, _ticketLedger, out _)) return false;
        ctx.ReadyForCompletion = true;
        return true;
    }

    public ScriptStatusResponse CompleteScript(CompleteScriptCommand command)
    {
        if (_scripts.TryGetValue(command.Ticket.TaskId, out var ctx) && !CanCompletePod(ctx))
            return PendingPodStop(command.Ticket, command.LastLogSequence);

        return CompleteScriptCore(command, null, out _);
    }

    /// <summary>
    /// V2's part in a Complete, which runs under the shared ticket lock. Before taking the lock V2 stopped the log stream, awaited the pod's termination
    /// and read its exit code (<paramref name="AwaitedExitCode"/>, null when no pod was tracked then); after dropping it, V2 deletes the pod and releases
    /// the isolation mutex (which launches the next queued script). <paramref name="RecordFinal"/> records the final result somewhere durable BEFORE the
    /// persisted state is released; it returns false when that failed, in which case the state file stays so a crash does not turn a finished script
    /// into an unknown one.
    /// </summary>
    internal sealed record DeferredCompletion(Func<ScriptStatusResponse, bool> RecordFinal, int? AwaitedExitCode);

    /// <summary>
    /// <paramref name="deferred"/> is null for V1, which does every step itself. <paramref name="taken"/> is the tracked pod this Complete took: the
    /// ticket's isolation mutex is then its to release, see <see cref="TakeForComplete"/>.
    /// </summary>
    internal ScriptStatusResponse CompleteScriptCore(CompleteScriptCommand command, DeferredCompletion? deferred, out ScriptPodContext? taken)
    {
        ScriptPodContext? ctx = null;

        try
        {
            ctx = TakeForComplete(command.Ticket.TaskId, out var terminal, out var launching);

            AfterTicketClaimedHookForTests?.Invoke();

            if (terminal is { State: ProcessState.Pending }) return PendingPodStop(command.Ticket, command.LastLogSequence);
            if (terminal != null) return CompleteTerminal(command.Ticket, terminal, deferred?.RecordFinal);

            if (ctx != null) return CompleteTrackedPod(command.Ticket, ctx, deferred);

            // A queued or launching script has no result yet, and its launch (not this Complete) owns its state and isolation mutex.
            // The answer stays Complete + UnknownResult as before: a V1 server reads any Complete answer's exit code as the result,
            // so a Running answer here (exit code 0) could be taken for success.
            if (launching) return CompletedResponse(command.Ticket, ScriptExitCodes.UnknownResult);

            DeletePersistedStateIfAny(WorkspaceFor(command.Ticket.TaskId));

            return CompletedResponse(command.Ticket, ScriptExitCodes.UnknownResult);
        }
        finally
        {
            taken = ctx;

            if (deferred == null && ctx != null) ReleaseMutexAndProcessPending(command.Ticket.TaskId);

            EvictStaleTerminalResults(TimeSpan.FromHours(1));
        }
    }

    private ScriptStatusResponse CompleteTerminal(ScriptTicket ticket, ScriptStatusResponse terminal, Func<ScriptStatusResponse, bool>? recordFinal)
    {
        _lostResults.TryRemove(ticket.TaskId, out _);
        _bestEffortCanceled.TryRemove(ticket.TaskId, out _);

        if (recordFinal?.Invoke(terminal) ?? true)
            DeletePersistedStateIfAny(WorkspaceFor(ticket.TaskId));

        return terminal;
    }

    private ScriptStatusResponse CompleteTrackedPod(ScriptTicket ticket, ScriptPodContext ctx, DeferredCompletion? deferred)
    {
        if (deferred == null)
        {
            StopLogStream(ctx);
            _podManager.WaitForPodTermination(ctx.PodName, PodTerminationWait);
        }

        var logs = DrainFinalLogs(ctx);
        var exitCode = deferred?.AwaitedExitCode ?? ReadPodExitCode(ctx);

        // Persist Complete state before workspace cleanup so a crash between
        // these two lines still lets a server redeliver and learn the exit code.
        PersistCompleteState(ticket.TaskId, ctx.WorkDir, exitCode, ctx.LogSequence);

        var final = new ScriptStatusResponse(ticket, ProcessState.Complete, exitCode, logs, ctx.LogSequence);

        if (deferred == null) DeleteScriptPod(ctx);

        if (deferred?.RecordFinal(final) ?? true)
            CleanupWorkspace(ctx.WorkDir);
        else
            StateOnlyWorkspace.Scrub(ctx.WorkDir);

        if (exitCode == 0)
            TentacleMetrics.ScriptCompleted();
        else
            TentacleMetrics.ScriptFailed();

        return final;
    }

    private int ReadPodExitCode(ScriptPodContext ctx)
        => _podManager.GetScriptContainerTermination(ctx.PodName)?.ExitCode ?? _podManager.GetPodExitCode(ctx.PodName);

    private void DeleteScriptPod(ScriptPodContext ctx)
    {
        if (!ctx.RequireProcessTreeStop)
        {
            _podManager.DeletePod(ctx.PodName, _kubernetesSettings.ScriptPodGracePeriodSeconds);
            _keySecrets.Delete(ctx.TicketId);
            return;
        }

        if (_podManager.TryRecordStoppedPodByName(ctx.TicketId, ctx.PodName, _ticketLedger, out var pod))
        {
            _ticketLedger.ClearLaunchIntent(ctx.TicketId);
            _podManager.DeleteStoppedPod(pod!, _kubernetesSettings.TentacleNamespace, _kubernetesSettings.ScriptPodGracePeriodSeconds);
            _keySecrets.Delete(ctx.TicketId);
        }
    }

    internal bool RetireTerminatedPod(V1Pod pod)
        => pod.Metadata?.Labels?.TryGetValue("squid.io/ticket-id", out var ticketId) == true
            && _podManager.RetireStoppedScriptPod(ticketId, pod, _kubernetesSettings.TentacleNamespace, _ticketLedger);

    private static readonly TimeSpan PodTerminationWait = TimeSpan.FromSeconds(30);

    /// <summary>Test-only: runs in Complete and Cancel once the ticket lock is released after they claimed (or found nothing to claim).</summary>
    internal Action? AfterTicketClaimedHookForTests { get; set; }

    /// <summary>Test-only: runs in Complete after it looked for a terminal result and before it takes the tracked pod.</summary>
    internal Action? CompleteTakeHookForTests { get; set; }

    /// <summary>
    /// Under the ticket lock, like every other step that takes a ticket out of tracked or terminal: the terminal result if any, else the tracked pod.
    /// The isolation mutex goes with the tracked pod: only the Complete or Cancel that takes it out of tracked releases it, never one that took a
    /// result or nothing (a launch, or whoever published the result, owns the mutex then). <paramref name="launching"/> is read first, see <see cref="IsQueuedOrLaunching"/>.
    /// </summary>
    private ScriptPodContext? TakeForComplete(string ticketId, out ScriptStatusResponse? terminal, out bool launching)
    {
        lock (_ticketLocks.For(ticketId))
        {
            if (_podStopsRequested.ContainsKey(ticketId) || _podStopsInProgress.ContainsKey(ticketId)
                || (_scripts.TryGetValue(ticketId, out var current) && current.RequireProcessTreeStop && !current.ReadyForCompletion))
            {
                launching = true;
                terminal = PendingPodStop(new ScriptTicket(ticketId), 0);
                return null;
            }

            launching = IsQueuedOrLaunching(ticketId);
            terminal = _terminalResults.TryRemove(ticketId, out var published) ? published.Response : null;

            CompleteTakeHookForTests?.Invoke();

            return terminal == null && _scripts.TryRemove(ticketId, out var ctx) ? ctx : null;
        }
    }

    public ScriptStatusResponse CancelScript(CancelScriptCommand command)
        => CancelPodScript(command.Ticket, command.LastLogSequence);

    internal Action? BeforeCancelCoreHookForTests { get; set; }

    private ScriptStatusResponse CancelPodScript(ScriptTicket ticket, long lastLogSequence, bool processQueue = true)
        => CancelPodScript(ticket, lastLogSequence, processQueue, out _, fenceUnknownTicket: true)!;

    private ScriptStatusResponse? CancelPodScript(ScriptTicket ticket, long lastLogSequence, bool processQueue, out bool resultLost, bool fenceUnknownTicket, bool v2 = false)
    {
        resultLost = false;
        var ticketId = ticket.TaskId;
        if (!ScriptTombstoneStore.IsValidTicketId(ticketId))
            throw new ArgumentException("Invalid script ticket.", nameof(ticket));

        BeforeCancelCoreHookForTests?.Invoke();
        ScriptPodContext? pod;
        PendingScript? pending;
        bool legacyFence;
        lock (_ticketLocks.For(ticketId))
        {
            if (TryHandCancelToLauncher(ticketId, out var strictStart))
                return v2 || strictStart ? PendingPodStop(ticket, lastLogSequence) : CompletedResponse(ticket, ScriptExitCodes.Canceled);

            _scripts.TryGetValue(ticketId, out pod);
            var knownStop = _ticketLedger.HasKnownTicketStop(ticketId);
            var fenceEpoch = _ticketLedger.ReadConfirmedStartFence(ticketId);
            if (pod?.PendingTimeout == null && (knownStop || fenceEpoch != null))
            {
                if (_terminalResults.TryGetValue(ticketId, out var existing))
                {
                    resultLost = _lostResults.ContainsKey(ticketId);
                    var prev = existing.Response;
                    return new ScriptStatusResponse(ticket, prev.State, prev.ExitCode, prev.Logs, prev.NextLogSequence)
                    {
                        StopConfirmed = true,
                        KnownTicketStopConfirmed = knownStop,
                        StartFenceEpoch = fenceEpoch
                    };
                }

                if (Tombstones.TryRead(ticketId) is { } fencedTombstone)
                {
                    resultLost = fencedTombstone.State == ScriptStateV2.ResultLost;
                    var code = fencedTombstone.State == ScriptStateV2.Completed ? fencedTombstone.ExitCode : ScriptExitCodes.UnknownResult;
                    return new ScriptStatusResponse(ticket, ProcessState.Complete, code, new List<ProcessOutput>(), lastLogSequence)
                    {
                        StopConfirmed = true,
                        KnownTicketStopConfirmed = knownStop,
                        StartFenceEpoch = fenceEpoch
                    };
                }

                return ConfirmedPodStop(ticket, lastLogSequence, knownStop, fenceEpoch);
            }
            legacyFence = _ticketLedger.IsStartFenced(ticketId);

            if (!_podStopsInProgress.TryAdd(ticketId, 0))
                return PendingPodStop(ticket, lastLogSequence);

            _pendingScripts.TryGetValue(ticketId, out pending);
            if (pod != null) _podStopsRequested[ticketId] = 0;
        }

        try
        {
            AfterTicketClaimedHookForTests?.Invoke();

            var workspaceDir = WorkspaceFor(ticketId);
            var stateFile = ScriptStateFile.TryRead(workspaceDir);
            var stateStore = _stateStoreFactory.Create(workspaceDir);
            var persistedStateExists = stateStore.Exists();
            var tombstone = Tombstones.TryRead(ticketId);
            var isBestEffortCanceled = _bestEffortCanceled.ContainsKey(ticketId);
            var queued = pending != null;
            var hasNormalArtifact = pod != null || queued || stateFile != null || persistedStateExists
                || tombstone != null || isBestEffortCanceled;
            // Before launch only the queued command carries the stop policy.
            var requireStrictStop = pending?.Command.RequireProcessTreeStop == true
                || pod?.RequireProcessTreeStop == true
                || stateFile?.RequireProcessTreeStop == true
                || _ticketLedger.HasLaunchIntent(ticketId)
                || _ticketLedger.HasPodActivationIntent(ticketId)
                || _ticketLedger.ReadPodActivationName(ticketId) != null
                || legacyFence;

            if (!requireStrictStop && hasNormalArtifact)
            {
                if (pod == null && !queued)
                {
                    if (_terminalResults.TryGetValue(ticketId, out var cachedTerminal))
                    {
                        resultLost = _lostResults.ContainsKey(ticketId);
                        return cachedTerminal.Response;
                    }

                    if (tombstone != null)
                    {
                        resultLost = tombstone.State == ScriptStateV2.ResultLost;
                        return new ScriptStatusResponse(
                            ticket,
                            ProcessState.Complete,
                            tombstone.State == ScriptStateV2.Completed ? tombstone.ExitCode : ScriptExitCodes.UnknownResult,
                            new List<ProcessOutput>(),
                            lastLogSequence);
                    }

                    if (persistedStateExists)
                    {
                        try
                        {
                            var persisted = stateStore.Load();
                            if (persisted.IsComplete())
                            {
                                resultLost = !persisted.ExitCode.HasValue;
                                return new ScriptStatusResponse(
                                    ticket,
                                    ProcessState.Complete,
                                    persisted.ExitCode ?? ScriptExitCodes.UnknownResult,
                                    new List<ProcessOutput>(),
                                    persisted.NextLogSequence);
                            }
                        }
                        catch (Exception ex) { Log.Debug(ex, "Could not load persisted script state for ticket {TicketId}", ticketId); }
                    }
                }

                if (pod != null)
                    StopLogStream(pod);

                var bestEffortStopped = pod == null
                    ? new ScriptStatusResponse(ticket, ProcessState.Complete, ScriptExitCodes.Canceled, new List<ProcessOutput>(), lastLogSequence)
                    : new ScriptStatusResponse(ticket, ProcessState.Complete, ScriptExitCodes.Canceled, DrainLogs(pod), pod.LogSequence);

                lock (_ticketLocks.For(ticketId))
                {
                    if (_terminalResults.TryGetValue(ticketId, out var existingTerminal) && !_lostResults.ContainsKey(ticketId))
                        bestEffortStopped = existingTerminal.Response;

                    _terminalResults[ticketId] = (bestEffortStopped, DateTimeOffset.UtcNow);
                    _bestEffortCanceled[ticketId] = 0;
                    BetweenPublishAndForgetHookForTests?.Invoke();
                    _lostResults.TryRemove(ticketId, out _);
                    if (queued && _pendingScripts.TryRemove(ticketId, out _)) Interlocked.Decrement(ref _pendingCount);
                    if (pod != null) _scripts.TryRemove(ticketId, out _);
                    _podStopsRequested.TryRemove(ticketId, out _);
                }

                if (pod != null)
                {
                    _podManager.DeletePod(pod.PodName, _kubernetesSettings.ScriptPodGracePeriodSeconds);
                    _keySecrets.Delete(ticketId);
                }
                else if (!queued)
                {
                    _podManager.DeletePod(stateFile?.PodName ?? KubernetesPodManager.GetScriptPodName(ticketId), _kubernetesSettings.ScriptPodGracePeriodSeconds);
                    _keySecrets.Delete(ticketId);
                }

                RemovePendingSecret(ticketId);
                DeletePersistedStateIfAny(workspaceDir);
                CleanupWorkspace(pod?.WorkDir ?? workspaceDir);

                if (processQueue) ReleaseMutexAndProcessPending(ticketId);
                else ReleaseLaunchMutex(ticketId);

                TentacleMetrics.ScriptCanceled();
                EvictStaleTerminalResults(TimeSpan.FromHours(1));
                return bestEffortStopped;
            }

            // An untracked pod may belong to an earlier agent instance. Consult
            // the API directly, even if today's workspace and status cache are empty.
            var mayHaveLaunched = legacyFence || _ticketLedger.HasLaunchIntent(ticketId)
                || _ticketLedger.HasPodActivationIntent(ticketId)
                || Tombstones.TryRead(ticketId) != null || _lostResults.ContainsKey(ticketId)
                || persistedStateExists;
            var timeout = pod?.PendingTimeout;
            var gracePeriod = timeout == null ? _kubernetesSettings.ScriptPodGracePeriodSeconds
                : _kubernetesSettings.OrphanPodGracePeriodSeconds;
            var knownPod = false;
            var expectedPodUid = string.IsNullOrEmpty(timeout?.PodUid) ? null : timeout.PodUid;
            if ((!queued || mayHaveLaunched) && !_podManager.TryStopScriptPod(ticketId, pod?.PodName,
                    mayHaveLaunched, gracePeriod, _ticketLedger, out knownPod, expectedPodUid))
                return PendingPodStop(ticket, lastLogSequence);

            var knownTicket = queued || knownPod;
            if (!knownTicket && !fenceUnknownTicket && !requireStrictStop && !hasNormalArtifact && !_terminalResults.ContainsKey(ticketId))
                return null;
            if (pod != null) StopLogStream(pod);
            var stopped = pod == null
                ? ConfirmedPodStop(ticket, lastLogSequence, knownTicket, knownTicket ? null : ScriptTombstoneStore.StopFenceEpoch)
                : new ScriptStatusResponse(ticket, ProcessState.Complete, timeout?.ExitCode ?? ScriptExitCodes.Canceled,
                    DrainLogs(pod), pod.LogSequence) { StopConfirmed = true, KnownTicketStopConfirmed = knownTicket };
            if (timeout != null)
            {
                stopped.Logs.Insert(0, new ProcessOutput(ProcessOutputSource.StdErr, timeout.Message));
                PersistCompleteState(ticketId, pod!.WorkDir, timeout.ExitCode, stopped.NextLogSequence);
            }
            lock (_ticketLocks.For(ticketId))
            {
                if (knownTicket) _ticketLedger.FenceStart(ticketId, knownTicket: true);
                else _ticketLedger.ConfirmStartFence(ticketId);
                _ticketLedger.ClearLaunchIntent(ticketId);
                if (timeout != null) _ticketLedger.ClearPendingPodTimeout(ticketId);
                if (_terminalResults.TryGetValue(ticketId, out var terminal) && !_lostResults.ContainsKey(ticketId))
                {
                    var previous = terminal.Response;
                    stopped = new ScriptStatusResponse(ticket, previous.State, previous.ExitCode,
                        previous.Logs, previous.NextLogSequence)
                    {
                        StopConfirmed = true,
                        KnownTicketStopConfirmed = knownTicket,
                        StartFenceEpoch = knownTicket ? null : ScriptTombstoneStore.StopFenceEpoch
                    };
                }
                else if (pod == null && Tombstones.TryRead(ticketId) is { } existingTombstone)
                {
                    resultLost = existingTombstone.State == ScriptStateV2.ResultLost;
                    var tombstoneExitCode = existingTombstone.State == ScriptStateV2.Completed
                        ? existingTombstone.ExitCode
                        : ScriptExitCodes.UnknownResult;
                    stopped = new ScriptStatusResponse(ticket, ProcessState.Complete, tombstoneExitCode,
                        new List<ProcessOutput>(), lastLogSequence)
                    {
                        StopConfirmed = true,
                        KnownTicketStopConfirmed = knownTicket,
                        StartFenceEpoch = knownTicket ? null : ScriptTombstoneStore.StopFenceEpoch
                    };
                }

                _terminalResults[ticketId] = (stopped, DateTimeOffset.UtcNow);
                BetweenPublishAndForgetHookForTests?.Invoke();
                if (resultLost) _lostResults[ticketId] = 0;
                else _lostResults.TryRemove(ticketId, out _);
                if (queued && _pendingScripts.TryRemove(ticketId, out _)) Interlocked.Decrement(ref _pendingCount);
                if (pod != null) _scripts.TryRemove(ticketId, out _);
                _podStopsRequested.TryRemove(ticketId, out _);
            }

            RemovePendingSecret(ticketId);
            _keySecrets.Delete(ticketId);
            if (pod != null) CleanupWorkspace(pod.WorkDir);
            else if (mayHaveLaunched) CleanupWorkspace(Path.Combine(_tentacleSettings.WorkspacePath, ticketId));

            if (processQueue) ReleaseMutexAndProcessPending(ticketId);
            else ReleaseLaunchMutex(ticketId);

            if (timeout == null) TentacleMetrics.ScriptCanceled();
            else TentacleMetrics.ScriptFailed();
            EvictStaleTerminalResults(TimeSpan.FromHours(1));
            return stopped;
        }
        finally
        {
            _podStopsInProgress.TryRemove(ticketId, out _);
        }
    }

    private static ScriptStatusResponse PendingPodStop(ScriptTicket ticket, long lastLogSequence)
        => new(ticket, ProcessState.Pending, 0, new List<ProcessOutput>(), lastLogSequence);

    private ScriptStatusResponse ConfirmedPodStop(ScriptTicket ticket, long lastLogSequence)
        => ConfirmedPodStop(ticket, lastLogSequence, _ticketLedger.HasKnownTicketStop(ticket.TaskId),
            _ticketLedger.ReadConfirmedStartFence(ticket.TaskId));

    private static ScriptStatusResponse ConfirmedPodStop(ScriptTicket ticket, long lastLogSequence, bool knownTicket, string? fenceEpoch)
        => new(ticket, ProcessState.Complete, ScriptExitCodes.Canceled, new List<ProcessOutput>(), lastLogSequence)
        {
            StopConfirmed = knownTicket || fenceEpoch != null,
            KnownTicketStopConfirmed = knownTicket,
            StartFenceEpoch = fenceEpoch
        };

    public string WorkspaceBasePath => _tentacleSettings.WorkspacePath;

    public ConcurrentDictionary<string, ScriptPodContext> ActiveScripts => _scripts;

    public ConcurrentDictionary<string, PendingScript> PendingScripts => _pendingScripts;

    public ConcurrentDictionary<string, IDisposable> MutexLocks => _mutexLocks;

    public ScriptIsolationMutex IsolationMutex => _isolationMutex;

    public void RestoreActiveScript(ScriptPodContext ctx, IDisposable? mutexHandle)
    {
        if (ctx.PendingTimeout != null) _podStopsRequested[ctx.TicketId] = 0;
        _scripts[ctx.TicketId] = ctx;

        if (mutexHandle != null)
            _mutexLocks[ctx.TicketId] = mutexHandle;

        Log.Information("Restored active script {TicketId} (pod: {PodName})", ctx.TicketId, ctx.PodName);
    }

    public void InjectTerminalResult(string ticketId, int exitCode, List<ProcessOutput> logs)
    {
        _terminalResults[ticketId] = (BuildTerminalResponse(ticketId, exitCode, logs), DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Injects a terminal result for a script the agent can no longer account for (restart recovery). V1 sees the usual
    /// UnknownResult code; V2 reports ResultLost for it, for as long as the entry lives and after it is evicted.
    /// </summary>
    public void InjectLostResult(string ticketId, List<ProcessOutput> logs)
    {
        _lostResults[ticketId] = 0;

        InjectTerminalResult(ticketId, ScriptExitCodes.UnknownResult, logs);
    }

    public void EvictStaleTerminalResults(TimeSpan maxAge)
    {
        var cutoff = DateTimeOffset.UtcNow - maxAge;

        foreach (var kvp in _terminalResults)
        {
            if (kvp.Value.CreatedAt < cutoff && _terminalResults.TryRemove(kvp.Key, out _))
            {
                _lostResults.TryRemove(kvp.Key, out _);
                _bestEffortCanceled.TryRemove(kvp.Key, out _);
            }
        }
    }

    public async Task WaitForDrainAsync(TimeSpan timeout)
    {
        _draining = true;

        Log.Information("Draining {Active} active and {Pending} pending scripts (timeout: {Timeout}s)", _scripts.Count, _pendingScripts.Count, timeout.TotalSeconds);

        using var cts = new CancellationTokenSource(timeout);

        try
        {
            while ((_scripts.Count > 0 || _pendingScripts.Count > 0) && !cts.IsCancellationRequested)
                await Task.Delay(500, cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected when timeout fires
        }

        if (_scripts.Count > 0)
            Log.Warning("Shutdown drain timed out with {Count} active scripts still running", _scripts.Count);
    }

    public void ReleaseMutexForTicket(string ticketId) => TryReleaseMutexForTicket(ticketId);

    private bool TryReleaseMutexForTicket(string ticketId)
    {
        lock (_ticketLocks.For(ticketId))
        {
            if (_podStopsRequested.ContainsKey(ticketId)) return false;
            if (!_mutexLocks.TryRemove(ticketId, out var lockHandle)) return true;

            lockHandle.Dispose();
        }

        ProcessPendingScripts();
        return true;
    }

    private void ReleaseMutexAndProcessPending(string ticketId)
    {
        ReleaseMutexForTicket(ticketId);
    }

    /// <summary>Test-only: runs after a queued script is marked in-flight and before it is removed from the pending queue.</summary>
    internal Action? BetweenStartMarkAndDequeueHookForTests { get; set; }

    private void ProcessPendingScripts(int depth = 0)
    {
        if (_draining) return;
        if (depth > 3) return;

        var launchedWriter = false;
        var retryNeeded = false;

        foreach (var kvp in _pendingScripts.OrderBy(p => p.Value.EnqueuedAt))
        {
            if (launchedWriter) break;

            var age = DateTimeOffset.UtcNow - kvp.Value.EnqueuedAt;

            if (age > _mutexTimeout)
            {
                TryExpirePending(kvp.Key, kvp.Value, age);

                continue;
            }

            if (!_isolationMutex.TryAcquire(kvp.Value.Command, out var handle))
                continue;

            if (!TryClaimPendingForLaunch(kvp.Key, kvp.Value, handle!))
            {
                handle!.Dispose();
                retryNeeded = true;
                continue;
            }

            if (LaunchClaimed(kvp.Value.Command).State != ProcessState.Running) continue;

            if (kvp.Value.Command.Isolation == ScriptIsolationLevel.FullIsolation)
                launchedWriter = true;
        }

        if (retryNeeded && !launchedWriter)
            ProcessPendingScripts(depth + 1);
    }

    /// <summary>
    /// Under the ticket lock, so a Cancel or a timeout of this queued script either took it from the queue first (false) or finds it launching.
    /// Marked in flight BEFORE it leaves the queue: a lock-free reader scanning pending, then in flight, never finds it in neither.
    /// </summary>
    private bool TryClaimPendingForLaunch(string ticketId, PendingScript pending, IDisposable mutexLock)
    {
        lock (_ticketLocks.For(ticketId))
        {
            if (_podStopsInProgress.ContainsKey(ticketId) || _ticketLedger.IsStartFenced(ticketId)
                || _ticketLedger.HasLaunchIntent(ticketId)) return false;
            if (!_pendingScripts.TryGetValue(ticketId, out var current) || !ReferenceEquals(current, pending)) return false;

            ClaimForLaunch(ticketId, mutexLock, pending.Command.RequireProcessTreeStop);

            BetweenStartMarkAndDequeueHookForTests?.Invoke();

            _pendingScripts.TryRemove(ticketId, out _);
        }

        Interlocked.Decrement(ref _pendingCount);

        return true;
    }

    private static ScriptStatusResponse CompletedResponse(ScriptTicket ticket, int exitCode)
        => new(ticket, ProcessState.Complete, exitCode, new List<ProcessOutput>(), 0);

    private static ProcessState MapPhaseToState(string? phase)
    {
        return phase switch
        {
            "Succeeded" => ProcessState.Complete,
            "Failed" => ProcessState.Complete,
            KubernetesPodManager.PhaseNotFound => ProcessState.Complete,
            _ => ProcessState.Running
        };
    }

    private void PersistPendingSecret(string ticketId, StartScriptCommand command)
    {
        if (_podOps == null) return;

        try
        {
            var secret = new V1Secret
            {
                Metadata = new V1ObjectMeta
                {
                    Name = $"squid-pending-{ticketId[..12]}",
                    NamespaceProperty = _kubernetesSettings.TentacleNamespace,
                    Labels = new Dictionary<string, string>
                    {
                        ["squid.io/context-type"] = "pending-script",
                        ["squid.io/ticket-id"] = ticketId
                    }
                },
                StringData = new Dictionary<string, string>
                {
                    ["ticketId"] = ticketId,
                    ["scriptBody"] = command.ScriptBody,
                    ["isolation"] = command.Isolation.ToString(),
                    ["isolationMutexName"] = command.IsolationMutexName ?? "",
                    ["targetNamespace"] = command.TargetNamespace ?? "",
                    ["enqueuedAt"] = DateTimeOffset.UtcNow.ToString("O")
                },
                Type = "Opaque"
            };

            _podOps.CreateOrReplaceSecret(secret, _kubernetesSettings.TentacleNamespace);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to persist pending script Secret for ticket {TicketId}", ticketId);
        }
    }

    private void RemovePendingSecret(string ticketId)
    {
        if (_podOps == null) return;

        try
        {
            _podOps.DeleteSecret($"squid-pending-{ticketId[..12]}", _kubernetesSettings.TentacleNamespace);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to remove pending Secret for ticket {TicketId}", ticketId);
        }
    }
}
