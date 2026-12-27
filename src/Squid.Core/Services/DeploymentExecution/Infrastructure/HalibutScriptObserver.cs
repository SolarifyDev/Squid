using Halibut;
using Squid.Core.Halibut.Resilience;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Settings.Halibut;
using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

public sealed class HalibutScriptObserver : IHalibutScriptObserver
{
    internal const int DefaultMaxLogEntries = 100_000;

    // Stable prefix of the truncation gap marker. Used both to render the marker
    // and to recognise a prior marker at the buffer head, so a re-truncation of
    // an otherwise-unchanged buffer doesn't emit a duplicate marker.
    internal const string TruncationMarkerPrefix = "[Squid] Older log lines were truncated here";

    private readonly ObserverSettings _observerSettings;
    private readonly LivenessSettings _livenessSettings;
    private readonly IAgentLivenessProbe? _livenessProbe;

    public HalibutScriptObserver() : this(new ObserverSettings(), new LivenessSettings(), livenessProbe: null) { }

    public HalibutScriptObserver(HalibutSetting halibutSetting, IAgentLivenessProbe livenessProbe = null)
        : this(halibutSetting?.Observer ?? new ObserverSettings(),
               halibutSetting?.Liveness ?? new LivenessSettings(),
               livenessProbe)
    { }

    public HalibutScriptObserver(ObserverSettings observerSettings)
        : this(observerSettings, new LivenessSettings(), livenessProbe: null) { }

    public HalibutScriptObserver(ObserverSettings observerSettings, LivenessSettings livenessSettings, IAgentLivenessProbe? livenessProbe)
    {
        _observerSettings = observerSettings ?? new ObserverSettings();
        _livenessSettings = livenessSettings ?? new LivenessSettings();
        _livenessProbe = livenessProbe;
    }

    // NOTE: Halibut RPC proxy calls (GetStatusAsync, CompleteScriptAsync, CancelScriptAsync)
    // do not accept CancellationToken — cancellation is only checked between polling intervals.
    // This is a known Halibut 8.x limitation.
    public Task<ScriptExecutionResult> ObserveAndCompleteAsync(
        Machine machine,
        IAsyncScriptService scriptClient,
        ScriptTicket ticket,
        TimeSpan scriptTimeout,
        CancellationToken ct,
        SensitiveValueMasker masker = null,
        ScriptStatusResponse initialStartResponse = null,
        ServiceEndPoint? endpoint = null,
        ScriptOutputSink outputSink = null)
        => ObserveAndCompleteAsync(machine, scriptClient, ticket, scriptTimeout, ct, masker, initialStartResponse, endpoint, outputSink, shouldCancelRemoteScript: null);

    public Task<ScriptExecutionResult> ObserveAndCompleteAsync(
        Machine machine,
        IAsyncScriptService scriptClient,
        ScriptTicket ticket,
        TimeSpan scriptTimeout,
        CancellationToken ct,
        SensitiveValueMasker masker,
        ScriptStatusResponse initialStartResponse,
        ServiceEndPoint? endpoint,
        ScriptOutputSink outputSink,
        RemoteScriptCancelDecision shouldCancelRemoteScript)
    {
        var initial = initialStartResponse == null ? null : V1ScriptAgentClient.ToNeutral(initialStartResponse);

        return ObserveAgentScriptAsync(machine, V1ScriptAgentClient.Wrap(scriptClient), ticket, scriptTimeout, ct, masker, initial, endpoint, outputSink, shouldCancelRemoteScript);
    }

    public async Task<ScriptExecutionResult> ObserveAgentScriptAsync(
        Machine machine,
        IScriptAgentClient scriptClient,
        ScriptTicket ticket,
        TimeSpan scriptTimeout,
        CancellationToken ct,
        SensitiveValueMasker masker,
        AgentScriptStatus initialStartResponse,
        ServiceEndPoint? endpoint,
        ScriptOutputSink outputSink,
        RemoteScriptCancelDecision shouldCancelRemoteScript)
    {
        var streamed = outputSink != null;
        var startTime = DateTime.UtcNow;
        var pollInterval = TimeSpan.FromMilliseconds(_observerSettings.InitialPollIntervalMs);
        var maxPollInterval = TimeSpan.FromMilliseconds(_observerSettings.MaxPollIntervalMs);
        var backoffFactor = _observerSettings.PollBackoffFactor;
        var statusResponse = initialStartResponse
            ?? new AgentScriptStatus(ticket, AgentScriptState.Pending, 0, new List<ProcessOutput>(), 0);
        var allLogs = new List<ProcessOutput>();
        List<ScriptOutputLine> unacknowledged = null;
        var maxLogEntries = _observerSettings.MaxLogEntries > 0 ? _observerSettings.MaxLogEntries : DefaultMaxLogEntries;
        var retryAfter = DateTimeOffset.MinValue;

        async Task StreamLinesAsync(IReadOnlyList<ScriptOutputLine> lines)
        {
            if (outputSink == null || lines == null || lines.Count == 0) return;

            var retrying = unacknowledged != null;
            if (retrying) unacknowledged.AddRange(lines);

            if (!ct.IsCancellationRequested && DateTimeOffset.UtcNow >= retryAfter)
            {
                try
                {
                    await outputSink(unacknowledged ?? lines, ct).ConfigureAwait(false);
                    unacknowledged = null;
                    return;
                }
                catch (Exception ex)
                {
                    // Retry on the next batch, then back off if the store remains unavailable.
                    if (retrying) retryAfter = DateTimeOffset.UtcNow.AddSeconds(5);
                    unacknowledged ??= new List<ScriptOutputLine>(lines);
                    unacknowledged.RemoveAll(line => line.Committed);
                    Log.Warning(ex, "[Deploy] Live log streaming failed for agent {MachineName}, buffering output", machine.Name);
                }
            }

            unacknowledged ??= new List<ScriptOutputLine>(lines);
            var overflow = unacknowledged.Count - maxLogEntries;
            if (overflow <= 0) return;

            unacknowledged.RemoveRange(0, overflow);
            unacknowledged.Insert(0, new ScriptOutputLine(BuildTruncationMessage(maxLogEntries), IsStdErr: false));
        }

        ScriptExecutionResult WithStreamState(ScriptExecutionResult result)
        {
            result.OutputStreamed = streamed && unacknowledged == null;
            result.UnacknowledgedOutput = unacknowledged;
            result.ServiceMessages = ReadServiceMessages(allLogs, masker);
            return result;
        }

        async Task TryFlushUnacknowledgedAsync()
        {
            if (outputSink == null || unacknowledged == null || unacknowledged.Count == 0) return;

            try
            {
                using var flushCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await outputSink(unacknowledged, flushCts.Token).ConfigureAwait(false);
                unacknowledged = null;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "[Deploy] Best-effort flush of {Count} unacknowledged log line(s) failed for agent {MachineName}", unacknowledged.Count, machine.Name);
            }
        }

        Task StreamBatchAsync(List<ProcessOutput> batch)
        {
            if (outputSink == null || batch == null || batch.Count == 0) return Task.CompletedTask;

            var lines = batch
                .OrderBy(l => l.Occurred)
                .Where(l => !string.IsNullOrEmpty(l.Text))
                .Select(l => new ScriptOutputLine(masker?.Mask(l.Text) ?? l.Text, l.Source == ProcessOutputSource.StdErr))
                .ToList();

            return StreamLinesAsync(lines);
        }

        // Cap the buffer; if truncation produced a gap marker, stream it too so
        // it persists even when the streaming path skips the bulk persist (the
        // marker is also left in allLogs for the non-streaming bulk path — so it
        // lands exactly once in either mode, however often the buffer is cut).
        async Task TruncateAndStreamMarkerAsync()
        {
            var marker = TruncateIfExceeded(allLogs);
            if (marker != null && unacknowledged == null)
                await StreamLinesAsync(new[] { new ScriptOutputLine(marker.Text, IsStdErr: false) }).ConfigureAwait(false);
        }

        if (initialStartResponse != null)
        {
            allLogs.AddRange(initialStartResponse.Logs);
            await TruncateAndStreamMarkerAsync().ConfigureAwait(false);
            LogOutput(initialStartResponse.Logs, machine.Name, masker);
            await StreamBatchAsync(initialStartResponse.Logs).ConfigureAwait(false);
        }

        // Agent liveness probe: independent probing stream alongside the main polling
        // loop. If the agent stops responding to capabilities probes N times in a row,
        // we abort the wait with AgentUnreachableException rather than sit for the
        // full scriptTimeout (which can be 30min+) waiting for GetStatusAsync to
        // eventually time out at the Halibut layer. Only started when a probe and
        // endpoint are both available — null-safe for tests and pre-wiring callers.
        CancellationTokenSource livenessCts = null;
        Task livenessTask = null;
        CancellationTokenSource stopRetryingCts = null;

        // The probe stream stops once the script is seen finished (a healthy agent's idle time is not probed) and starts again if the agent
        // then answers "not yet complete": observation goes on, and so must the detection of an agent that has gone away.
        void StartLiveness()
        {
            stopRetryingCts?.Dispose();
            livenessCts?.Dispose();

            livenessCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            livenessTask = StartLivenessProbeLoop(machine, endpoint, livenessCts);
            stopRetryingCts = BindStopRetryingOnLivenessFault(scriptClient, livenessTask);
        }

        StartLiveness();

        // Cancellation while waiting between polls: cancel-or-leave the remote script, then propagate.
        async Task DelayBeforeNextPollAsync()
        {
            var agentWaited = statusResponse.Waited;

            try
            {
                await Task.Delay(agentWaited ? TimeSpan.FromMilliseconds(_observerSettings.StatusWaitGapMs) : pollInterval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await CancelUnlessPausingAsync(scriptClient, ticket, statusResponse.NextLogSequence, shouldCancelRemoteScript, interruptionIsFinal: true).ConfigureAwait(false);
                throw;
            }

            if (agentWaited) return;

            pollInterval = TimeSpan.FromMilliseconds(Math.Min(pollInterval.TotalMilliseconds * backoffFactor, maxPollInterval.TotalMilliseconds));
        }

        async Task AddAndStreamLogsAsync(List<ProcessOutput> logs)
        {
            allLogs.AddRange(logs);
            await TruncateAndStreamMarkerAsync().ConfigureAwait(false);
            LogOutput(logs, machine.Name, masker);
            await StreamBatchAsync(logs).ConfigureAwait(false);
        }

        async Task<ScriptExecutionResult> BuildLostResultAsync(AgentScriptState lostState)
        {
            livenessCts.Cancel();

            var lines = allLogs
                .OrderBy(l => l.Occurred)
                .Where(l => !string.IsNullOrEmpty(l.Text))
                .Select(l => masker?.Mask(l.Text) ?? l.Text)
                .ToList();

            var lost = LostScriptResult.Build(lostState, machine.Name, ticket, lines);
            await StreamLinesAsync(new[] { new ScriptOutputLine(lost.StderrLines[0], IsStdErr: true) }).ConfigureAwait(false);

            return WithStreamState(lost);
        }

        AgentScriptCompletion completion;

        try
        {
            while (true)
            {
                while (!statusResponse.IsTerminal)
                {
                    if (DateTime.UtcNow - startTime > scriptTimeout)
                    {
                        Log.Warning("[Deploy] Script execution timeout ({TimeoutMinutes}m) on agent {MachineName}, cancelling",
                            scriptTimeout.TotalMinutes, machine.Name);
                        var stopped = await TryCancelScriptAsync(scriptClient, ticket, statusResponse.NextLogSequence).ConfigureAwait(false);

                        var collectedLogLines = allLogs
                            .OrderBy(l => l.Occurred)
                            .Where(l => !string.IsNullOrEmpty(l.Text))
                            .Select(l => masker?.Mask(l.Text) ?? l.Text)
                            .ToList();

                        var timeoutLine = $"Script execution exceeded {scriptTimeout.TotalMinutes}-minute timeout";
                        collectedLogLines.Add(timeoutLine);
                        await StreamLinesAsync(new[] { new ScriptOutputLine(timeoutLine, IsStdErr: true) }).ConfigureAwait(false);

                        return WithStreamState(new ScriptExecutionResult
                        {
                            Success = false,
                            ExitCode = ScriptExitCodes.Timeout,
                            RemoteStopConfirmed = stopped,
                            LogLines = collectedLogLines
                        });
                    }

                    try
                    {
                        ct.ThrowIfCancellationRequested();

                        // If the background liveness loop raised AgentUnreachableException
                        // it will have faulted; surface that here as a transient failure
                        // rather than waiting the full scriptTimeout.
                        if (livenessTask.IsFaulted)
                        {
                            var unreachable = FindUnreachable(livenessTask);
                            if (unreachable != null)
                            {
                                Log.Warning("[Deploy] Agent {MachineName} unreachable after {Failures} consecutive probe failures — aborting wait",
                                    machine.Name, unreachable.ConsecutiveFailures);
                                await CancelUnlessPausingAsync(scriptClient, ticket, statusResponse.NextLogSequence, shouldCancelRemoteScript, interruptionIsFinal: false).ConfigureAwait(false);
                                throw unreachable;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        await CancelUnlessPausingAsync(scriptClient, ticket, statusResponse.NextLogSequence, shouldCancelRemoteScript, interruptionIsFinal: true).ConfigureAwait(false);
                        throw;
                    }

                    statusResponse = await GetStatusOrInterruptAsync(machine, scriptClient, ticket, statusResponse.NextLogSequence, shouldCancelRemoteScript, livenessTask, ct).ConfigureAwait(false);

                    await AddAndStreamLogsAsync(statusResponse.Logs).ConfigureAwait(false);

                    if (!statusResponse.IsTerminal)
                        await DelayBeforeNextPollAsync().ConfigureAwait(false);
                }

                // The agent says it never had the script, or lost its outcome (V2 only): it may have run, so it is
                // never re-run here — the action fails with an explicit message instead.
                if (statusResponse.State != AgentScriptState.Completed)
                    return await BuildLostResultAsync(statusResponse.State).ConfigureAwait(false);

                // Script finished normally — stop the liveness probe loop.
                livenessCts.Cancel();
                try { await livenessTask.ConfigureAwait(false); }
                catch { /* probe loop swallows its own exceptions into the task result */ }

                completion = await scriptClient.CompleteAsync(ticket, statusResponse.NextLogSequence).ConfigureAwait(false);

                await AddAndStreamLogsAsync(completion.Final?.Logs ?? new List<ProcessOutput>()).ConfigureAwait(false);

                if (completion.Outcome != AgentCompleteOutcome.NotYetComplete) break;

                // A completion racing a cancel can report the ticket is still active.
                statusResponse = completion.Final is { IsTerminal: false } stillGoing ? stillGoing : statusResponse with { State = AgentScriptState.Running };
                StartLiveness();
                await DelayBeforeNextPollAsync().ConfigureAwait(false);
            }
        }
        catch
        {
            await TryFlushUnacknowledgedAsync().ConfigureAwait(false);
            throw;
        }
        finally
        {
            livenessCts?.Cancel();
            livenessCts?.Dispose();
            stopRetryingCts?.Dispose();
        }

        // Complete answered "already completed" / "unknown" after a lost response: the exit code GetStatus
        // already observed is the real outcome; only the agent-side release is unconfirmed.
        var finalStatus = completion.Outcome == AgentCompleteOutcome.Completed ? completion.Final : statusResponse;
        var exitCode = finalStatus.ExitCode;

        var orderedLogs = allLogs
            .OrderBy(l => l.Occurred)
            .Where(l => !string.IsNullOrEmpty(l.Text))
            .ToList();

        var logLines = orderedLogs.Select(l => masker?.Mask(l.Text) ?? l.Text).ToList();

        var stderrLines = orderedLogs
            .Where(l => l.Source == ProcessOutputSource.StdErr)
            .Select(l => masker?.Mask(l.Text) ?? l.Text)
            .ToList();

        var success = exitCode == 0;

        if (!success)
            Log.Error("[Deploy] Script failed on agent {MachineName} with exit code {ExitCode}",
                machine.Name, exitCode);
        else
            Log.Information("[Deploy] Script completed successfully on agent {MachineName}", machine.Name);

        return WithStreamState(new ScriptExecutionResult
        {
            Success = success,
            LogLines = logLines,
            StderrLines = stderrLines,
            ExitCode = exitCode,
            RemoteStopConfirmed = finalStatus.ConfirmsStopFor(ticket) ? true : null
        });
    }

    private static List<string> ReadServiceMessages(List<ProcessOutput> logs, SensitiveValueMasker masker)
        => logs.Where(l => ServiceMessageParser.IsServiceMessage(l.Text)).OrderBy(l => l.Occurred).Select(l => masker?.MaskWholeValues(l.Text) ?? l.Text).ToList();

    private static AgentUnreachableException FindUnreachable(Task livenessTask)
        => livenessTask.Exception?.Flatten().InnerExceptions.OfType<AgentUnreachableException>().FirstOrDefault();

    /// <summary>
    /// A retrying client keeps re-asking a dead agent for up to its budget; once the liveness probe has
    /// declared the agent unreachable that is pointless, so the retries are told to stop. Returns the
    /// registration to dispose; null for a plain client (no retries, nothing to stop).
    /// </summary>
    private static CancellationTokenSource BindStopRetryingOnLivenessFault(IScriptAgentClient scriptClient, Task livenessTask)
    {
        if (scriptClient is not IStopRetryingAware aware) return null;

        var stopRetryingCts = new CancellationTokenSource();
        aware.BindStopRetrying(stopRetryingCts.Token);
        _ = livenessTask.ContinueWith(_ => { try { stopRetryingCts.Cancel(); } catch (ObjectDisposedException) { } }, TaskContinuationOptions.OnlyOnFaulted);

        return stopRetryingCts;
    }

    /// <summary>
    /// GetStatus with the interruption handling the polling loop applies elsewhere: a cancellation that
    /// fires while a (retrying) call is backing off cancels-or-leaves the remote script exactly like a
    /// cancellation during the poll delay; a transient failure that coincides with the liveness probe
    /// giving up surfaces as <see cref="AgentUnreachableException"/> — the same pause signal the loop
    /// raises — but only for a retrying client, so plain clients keep surfacing their own exception.
    /// </summary>
    private static async Task<AgentScriptStatus> GetStatusOrInterruptAsync(Machine machine, IScriptAgentClient scriptClient, ScriptTicket ticket, long nextLogSequence, RemoteScriptCancelDecision shouldCancelRemoteScript, Task livenessTask, CancellationToken ct)
    {
        try
        {
            return await scriptClient.GetStatusAsync(ticket, nextLogSequence).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await CancelUnlessPausingAsync(scriptClient, ticket, nextLogSequence, shouldCancelRemoteScript, interruptionIsFinal: true).ConfigureAwait(false);
            throw;
        }
        catch (Exception) when (scriptClient is IStopRetryingAware && livenessTask.IsFaulted && FindUnreachable(livenessTask) != null)
        {
            var unreachable = FindUnreachable(livenessTask);

            Log.Warning("[Deploy] Agent {MachineName} unreachable after {Failures} consecutive probe failures — aborting wait", machine.Name, unreachable.ConsecutiveFailures);
            await CancelUnlessPausingAsync(scriptClient, ticket, nextLogSequence, shouldCancelRemoteScript, interruptionIsFinal: false).ConfigureAwait(false);

            throw unreachable;
        }
    }

    private Task StartLivenessProbeLoop(Machine machine, ServiceEndPoint? endpoint, CancellationTokenSource linkedCts)
    {
        if (_livenessProbe == null || endpoint == null)
            return Task.CompletedTask;

        var probeInterval = TimeSpan.FromSeconds(Math.Max(1, _livenessSettings.ProbeIntervalSeconds));
        var probeTimeout = TimeSpan.FromSeconds(Math.Max(1, _livenessSettings.ProbeTimeoutSeconds));
        var threshold = Math.Max(1, _livenessSettings.FailureThreshold);

        return Task.Run(async () =>
        {
            var consecutiveFailures = 0;
            while (!linkedCts.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(probeInterval, linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { return; }

                if (linkedCts.IsCancellationRequested) return;

                bool alive;
                try
                {
                    alive = await _livenessProbe.ProbeAsync(endpoint, probeTimeout, linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (linkedCts.IsCancellationRequested) { return; }
                catch { alive = false; }

                if (alive)
                {
                    consecutiveFailures = 0;
                    continue;
                }

                consecutiveFailures++;
                Log.Debug("[Deploy] Liveness probe failed for {MachineName} ({Count}/{Threshold})",
                    machine.Name, consecutiveFailures, threshold);

                if (consecutiveFailures >= threshold)
                    throw new AgentUnreachableException(machine.Name, consecutiveFailures);
            }
        }, linkedCts.Token);
    }

    private static void LogOutput(List<ProcessOutput> logs, string machineName, SensitiveValueMasker masker)
    {
        foreach (var log in logs)
            Log.Information("[Deploy:Agent] Machine={MachineName}, Source={Source}, Message={Message}",
                machineName, log.Source, masker?.Mask(log.Text) ?? log.Text);
    }

    /// <summary>
    /// Cap the in-memory log buffer for a single script. When truncation occurs,
    /// inserts an operator-visible gap marker at the head and RETURNS it so the
    /// caller can also stream it — without a marker the operator's log silently
    /// jumps (oldest lines vanish with only a Seq warning). Returns null when no
    /// truncation was needed, or when the marker was returned before.
    /// </summary>
    private ProcessOutput TruncateIfExceeded(List<ProcessOutput> logs)
    {
        var max = _observerSettings.MaxLogEntries > 0 ? _observerSettings.MaxLogEntries : DefaultMaxLogEntries;

        // A marker already at the head shouldn't itself count toward the cap —
        // otherwise it would trigger a redundant re-truncation (and a duplicate
        // marker) on the next call even when no real lines need dropping.
        var hasMarker = logs.Count > 0 && logs[0].Text?.StartsWith(TruncationMarkerPrefix, StringComparison.Ordinal) == true;
        var realCount = logs.Count - (hasMarker ? 1 : 0);

        if (realCount <= max) return null;

        if (hasMarker) logs.RemoveAt(0);   // drop the stale marker; a fresh one is re-inserted below

        var overflow = logs.Count - max;
        logs.RemoveRange(0, overflow);
        Log.Warning("[Deploy] Log buffer exceeded {Max} entries, truncated {Overflow} oldest entries", max, overflow);

        // Anchor the marker to the oldest-retained entry's timestamp so the
        // stable Occurred-ordering keeps it just ahead of that entry (i.e. at
        // the head of the final log). Source = StdOut so it surfaces as an
        // informational notice, never a false error signal.
        var anchor = logs.Count > 0 ? logs[0].Occurred : DateTimeOffset.UtcNow;
        var marker = new ProcessOutput(
            ProcessOutputSource.StdOut,
            BuildTruncationMessage(max),
            anchor);
        logs.Insert(0, marker);
        return hasMarker ? null : marker;
    }

    private static string BuildTruncationMessage(int max)
        => $"{TruncationMarkerPrefix} - this step's output exceeded the {max}-line retention buffer and the oldest lines were dropped.";

    /// <summary>
    /// Cancel the remote script on an interruption — unless the caller said the interruption is only a
    /// pause. Without a decision (upgrade strategies, legacy callers) every interruption cancels, as
    /// before. With one: a cancellation-token interruption cancels only when the decision says the
    /// outcome is final; an unreachable agent (<paramref name="interruptionIsFinal"/> false) never
    /// cancels, because the deployment pauses and the script must survive for the resume to re-attach —
    /// and for a polling agent a queued CancelScript would be delivered on reconnect and kill it.
    /// </summary>
    private static Task CancelUnlessPausingAsync(IScriptAgentClient scriptClient, ScriptTicket ticket, long lastLogSequence, RemoteScriptCancelDecision shouldCancelRemoteScript, bool interruptionIsFinal)
    {
        if (shouldCancelRemoteScript != null && !(interruptionIsFinal && shouldCancelRemoteScript()))
        {
            Log.Information("[Deploy] Leaving script with ticket {Ticket} running on the agent: the task is pausing, a resume will re-attach", ticket.TaskId);
            return Task.CompletedTask;
        }

        return TryCancelScriptAsync(scriptClient, ticket, lastLogSequence);
    }

    private static async Task<bool> TryCancelScriptAsync(
        IScriptAgentClient scriptClient, ScriptTicket ticket, long lastLogSequence)
    {
        try
        {
            var reply = await scriptClient.CancelAsync(ticket, lastLogSequence).ConfigureAwait(false);
            return reply.ConfirmsStopFor(ticket)
                || (reply.LegacyTicketStopConfirmed && reply.State == AgentScriptState.Completed && reply.Ticket?.TaskId == ticket.TaskId);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[Deploy] Failed to cancel script with ticket {Ticket}", ticket.TaskId);
            return false;
        }
    }
}
