using Squid.Core.Extensions;
using Squid.Core.Observability;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Security;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

public sealed partial class ExecuteStepsPhase(
    IActionHandlerRegistry actionHandlerRegistry,
    IDeploymentLifecycle lifecycle,
    IDeploymentInterruptionService interruptionService,
    IDeploymentCheckpointService checkpointService,
    IServerTaskService serverTaskService,
    ITransportRegistry transportRegistry,
    IExternalFeedDataProvider externalFeedDataProvider,
    IPackageAcquisitionService packageAcquisitionService,
    IServiceMessageParser serviceMessageParser,
    IIntentRendererRegistry intentRendererRegistry,
    IVariableEncryptionService variableEncryptionService) : IDeploymentPipelinePhase
{
    public int Order => 500;

    private DeploymentTaskContext _ctx;
    private int _currentBatchIndex;

    // P0-A.3 (2026-04-24 audit): parallel target executors write per-target completion
    // via MarkTargetCompleted → GetOrCreateBatchState. Plain Dictionary races — non-atomic
    // TryGetValue-then-Add loses mutations when two threads both see "not present".
    // ConcurrentDictionary.GetOrAdd gives us atomic one-instance-per-key semantics.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, Squid.Core.Services.Deployments.Checkpoints.BatchCheckpointState> _batchStates = new();

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        _ctx = ctx;
        var hasLegacyCoverage = ctx.ResumeBatchStates.Values.Any(batch => batch.IsLegacy || batch.StepStates.Values
            .Any(step => step.CompletedMachineIds.Count > 0 && step.SuccessfulActionMachineIds == null));

        _batchStates.Clear();
        foreach (var (batch, state) in ctx.ResumeBatchStates)
            _batchStates[batch] = state;

        // Re-seed the captured set from the restored checkpoint so the NEXT checkpoint still
        // carries the previous run's outputs. Without this a deployment that pauses twice
        // would checkpoint only what it captured since the most recent resume, silently
        // dropping everything the earlier run produced. Seeded here rather than in
        // PrepareDeploymentPhase because protection needs the encryption service and the
        // same KDF scope as every other write to this set.
        _ctx.CapturedOutputVariables.Add(_ctx.RestoredOutputVariables, ProtectForCheckpoint);

        // Root span for the entire deployment execution. Child spans (batch,
        // step, target) attach automatically via System.Diagnostics.Activity's
        // async-local parenting. If no OTel listener is registered, this is a
        // cheap null — no allocation, no overhead.
        using var deploymentSpan = DeploymentTracing.StartDeployment(
            _ctx.ServerTaskId,
            _ctx.Deployment?.Id ?? 0,
            _ctx.Release?.Version ?? "unknown");

        try
        {
            await ExecuteDeploymentStepsAsync(ct).ConfigureAwait(false);

            if (!hasLegacyCoverage)
            {
                var stepStates = _batchStates.Values.SelectMany(batch => batch.StepStates.Values).ToList();
                ctx.DeployedToMachineIds = stepStates
                    .Where(step => step.SuccessfulActionMachineIds != null).SelectMany(step => step.SuccessfulActionMachineIds)
                    .Except(stepStates.SelectMany(step => step.FailedMachineIds)).Order().ToList();
            }
        }
        catch (Exception ex)
        {
            deploymentSpan?.RecordException(ex);
            throw;
        }
    }

    private async Task ExecuteDeploymentStepsAsync(CancellationToken ct)
    {
        var orderedSteps = _ctx.Steps.OrderBy(p => p.StepOrder).ToList();
        var batches = StepBatcher.BatchSteps(orderedSteps);
        var stepSortOrderByStep = orderedSteps.ToDictionary(step => step, step => step.StepOrder);

        ExpandLegacyBatchStates(batches);

        _currentBatchIndex = 0;

        await EnsureCheckpointRowAsync(ct).ConfigureAwait(false);

        // A step that suspends the task cancels this token: every sibling step and target stops (leaving its agent script running) instead of
        // carrying on behind a Paused task that a resume may then pick up. The checkpoint writes keep using the run's own token.
        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _ctx.SuspendToken);

        foreach (var batch in batches)
        {
            if (_ctx.ResumeFromBatchIndex.HasValue && _currentBatchIndex <= _ctx.ResumeFromBatchIndex.Value)
            {
                Log.Information("[Deploy] Skipping batch {BatchIndex} (already completed in previous run)", _currentBatchIndex);
                await ReacquireSkippedPackagesAsync(batch, stepSortOrderByStep, runCts.Token).ConfigureAwait(false);
                _currentBatchIndex++;
                continue;
            }

            using var batchSpan = DeploymentTracing.StartBatch(_currentBatchIndex);

            var batchEntries = batch.Select(step => (Step: step, SortOrder: stepSortOrderByStep[step])).ToList();
            var batchResults = await ExecuteBatchAsync(batchEntries, runCts.Token).ConfigureAwait(false);

            ApplyBatchResults(batchResults);

            if (_ctx.PersistBatchProgress)
                await PersistCheckpointAsync(_currentBatchIndex, ct).ConfigureAwait(false);

            _currentBatchIndex++;
        }
    }

    // The acquired packages live only in this run's context, so a resumed run that skips the completed acquisition batch would hand the later steps no package at all.
    // Skipping that batch acquires the release's packages again; one acquisition covers every package, so later skipped acquisition batches have nothing to add.
    private async Task ReacquireSkippedPackagesAsync(List<DeploymentStepDto> batch, Dictionary<DeploymentStepDto, int> stepSortOrderByStep, CancellationToken ct)
    {
        var acquisition = batch.FirstOrDefault(IsSyntheticStep);

        if (acquisition == null || _ctx.AcquiredPackages.Count > 0) return;

        Log.Information("[Deploy] Acquiring packages again for the resumed run: the batch that acquired them completed in a previous run");

        await AcquirePackagesAsync(stepSortOrderByStep[acquisition], ct).ConfigureAwait(false);
    }

    // Every step of the batch runs at once. A suspend cancels the siblings, whose own cancellation exceptions must not mask it: the suspension is
    // what the runner has to see (the task is already Paused), so it wins over whatever the stopped siblings threw.
    private async Task<StepExecutionResult[]> ExecuteBatchAsync(List<(DeploymentStepDto Step, int SortOrder)> entries, CancellationToken ct)
    {
        try
        {
            var running = new List<Task<StepExecutionResult>>(entries.Count);
            var first = entries[0];

            // A StartWithPrevious script can share the synthetic acquisition batch. Keep the checkpoint boundary,
            // but finish acquisition before preparing an intent that reads the archive.
            if (IsSyntheticStep(first.Step) && entries.Skip(1).Any(entry => entry.Step.Actions?.Any(UsesPackageScript) == true))
            {
                var acquisition = ExecuteStepAcrossTargetsAsync(first.Step, first.SortOrder, ct);
                await acquisition.ConfigureAwait(false);
                running.Add(acquisition);
            }

            running.AddRange(entries.Skip(running.Count).Select(entry => ExecuteStepAcrossTargetsAsync(entry.Step, entry.SortOrder, ct)));
            return await Task.WhenAll(running).ConfigureAwait(false);
        }
        catch (Exception) when (_ctx.Suspended != null)
        {
            throw _ctx.Suspended;
        }
    }

    private static bool UsesPackageScript(DeploymentActionDto action) => action is { IsDisabled: false }
        && string.Equals(action.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase)
        && RunScriptSourceConfiguration.MayReadPackage(action);

    /// <summary>
    /// Resume-by-ticket: ensure a checkpoint row exists before any script is
    /// dispatched, so in-flight tickets recorded mid-batch (by
    /// <see cref="Squid.Core.Services.Deployments.Checkpoints.IInFlightScriptStore"/>)
    /// have a row to land on — the first batch-boundary save happens only AFTER
    /// batch 0's scripts have already been dispatched.
    ///
    /// <para><b>Insert-only-if-absent</b>: on resume the row already holds the
    /// real prior state (loaded by <c>ResumeCheckpointPhase</c>) and MUST NOT be
    /// clobbered. A fresh row carries <c>LastCompletedBatchIndex = -1</c> +
    /// empty state, which makes resume re-run from batch 0 — identical to the
    /// pre-existing "no row yet" behaviour, only now with the in-flight ledger
    /// available for re-attach.</para>
    /// </summary>
    private async Task EnsureCheckpointRowAsync(CancellationToken ct)
        => await RunCheckpointWriteWithRetryAsync(
            () => checkpointService.EnsureExistsAsync(_ctx.ServerTaskId, _ctx.Deployment?.Id, ct),
            "ensure the checkpoint row exists",
            "Resume-by-ticket is disabled for this run; a mid-script server restart will re-dispatch instead of re-attaching.",
            ct, required: _ctx.RequireDispatchTicket).ConfigureAwait(false);

    /// <summary>
    /// Maximum attempts for <see cref="PersistCheckpointAsync"/> before
    /// escalating to <c>Log.Error</c> and proceeding without checkpoint
    /// persistence. With 3 attempts there are 2 inter-attempt backoffs
    /// (the final attempt's failure is the terminal log, not a wait).
    /// See <see cref="CheckpointPersistInitialDelay"/> for the actual
    /// sleep durations. Covers transient DB hiccups (connection blip,
    /// brief lock contention) without delaying steady-state deploys
    /// noticeably.
    /// </summary>
    internal const int CheckpointPersistMaxAttempts = 3;

    /// <summary>
    /// Initial backoff after the first failed persist. Subsequent
    /// backoffs are computed as <c>previous × 3</c> (cubic-style
    /// exponential — the test harness pins this multiplier).
    ///
    /// <para>With <see cref="CheckpointPersistMaxAttempts"/>=3 the
    /// actual sequence the loop applies is:</para>
    /// <list type="bullet">
    ///   <item>after attempt 1 fails → wait 200ms</item>
    ///   <item>after attempt 2 fails → wait 600ms</item>
    ///   <item>after attempt 3 fails → terminal Log.Error (no wait)</item>
    /// </list>
    ///
    /// <para>Total backoff in the all-fail case: ~800 ms.</para>
    /// </summary>
    internal static readonly TimeSpan CheckpointPersistInitialDelay = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// P0-5: persist the checkpoint with retry + exponential backoff.
    ///
    /// <para><b>Pre-fix</b>: a single DB write attempt; on failure the
    /// catch logged at <c>Warning</c> level and continued. A transient
    /// DB blip (connection drop, brief deadlock with concurrent writers)
    /// silently lost the checkpoint — resume after a server restart
    /// would replay batches the agent had already completed, doubling
    /// up side effects. The <c>Warning</c> level meant operators
    /// running production at <c>Error</c> threshold never saw the loss.</para>
    ///
    /// <para><b>Post-fix</b>: up to <see cref="CheckpointPersistMaxAttempts"/>
    /// attempts with exponential backoff. If ALL attempts fail, escalate
    /// to <c>Log.Error</c> so the partial-resume hazard surfaces in
    /// alerting that's typically configured at Error threshold. We still
    /// continue execution — the deploy itself isn't broken, only the
    /// crash-recovery story is degraded for this single batch.</para>
    ///
    /// <para><b>Why retry-all-exceptions</b>: the failure modes here are
    /// dominated by transient DB issues (connection drop, lock wait
    /// timeout). Permanent failures (constraint violation, disk full)
    /// are rare from this schema; a 3-attempt retry costs ≤ 2.6 s in
    /// the unlikely permanent case but recovers the much-more-common
    /// transient case for free.</para>
    /// </summary>
    private async Task PersistCheckpointAsync(int batchIndex, CancellationToken ct)
    {
        var outputVariablesJson = SerializeOutputVariables();
        var batchStatesJson = SerializeBatchStates();

        var checkpoint = new DeploymentExecutionCheckpoint
        {
            ServerTaskId = _ctx.ServerTaskId,
            DeploymentId = _ctx.Deployment?.Id,
            LastCompletedBatchIndex = batchIndex,
            FailureEncountered = _ctx.FailureEncountered,
            OutputVariablesJson = outputVariablesJson,
            BatchStatesJson = batchStatesJson
            // InFlightScriptsJson is owned by IInFlightScriptStore and deliberately
            // left untouched here — see DeploymentCheckpointService.SaveAsync.
        };

        await RunCheckpointWriteWithRetryAsync(
            () => checkpointService.SaveAsync(checkpoint, ct),
            $"persist checkpoint at batch {batchIndex}",
            "A server restart at this point will replay batches that completed in the current run — manual reconciliation may be needed.",
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Shared retry + exponential backoff for a checkpoint DB write — used by
    /// both the batch-boundary persist and the up-front ensure-row. Up to
    /// <see cref="CheckpointPersistMaxAttempts"/> attempts; transient DB blips
    /// (connection drop, lock-wait) recover for free. On exhaustion it escalates
    /// to <c>Log.Error</c> (so Error-threshold alerting catches it) and RETURNS —
    /// the deploy keeps progressing, only the crash-recovery story is degraded.
    /// Cancellation propagates immediately.
    ///
    /// <para>Before this was extracted, only the batch-boundary persist retried;
    /// the ensure-row was a single un-retried write, so one transient blip could
    /// silently disable resume-by-ticket for the whole run. Both now share this.</para>
    /// </summary>
    private async Task RunCheckpointWriteWithRetryAsync(Func<Task> write, string operation, string exhaustedGuidance, CancellationToken ct, bool required = false)
    {
        var delay = CheckpointPersistInitialDelay;
        Exception lastException = null;

        for (var attempt = 1; attempt <= CheckpointPersistMaxAttempts; attempt++)
        {
            try
            {
                await write().ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < CheckpointPersistMaxAttempts)
            {
                lastException = ex;
                Log.Warning(ex,
                    "[Deploy] Failed to {Operation}, attempt {Attempt}/{MaxAttempts}, retrying in {Delay}ms",
                    operation, attempt, CheckpointPersistMaxAttempts, delay.TotalMilliseconds);

                try
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }

                delay = TimeSpan.FromMilliseconds(delay.TotalMilliseconds * 3);
            }
            catch (Exception ex)
            {
                lastException = ex;
            }
        }

        if (required)
            throw new InvalidOperationException($"Cannot {operation} for task {_ctx.ServerTaskId}. No scripts were dispatched.", lastException);

        Log.Error(lastException,
            "[Deploy] Failed to {Operation} after {MaxAttempts} attempts. {Guidance}",
            operation, CheckpointPersistMaxAttempts, exhaustedGuidance);
    }

    internal string SerializeBatchStates()
    {
        if (_batchStates.Count == 0) return "{}";

        var keyed = _batchStates.ToDictionary(kv => kv.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), kv => kv.Value.Snapshot());
        return System.Text.Json.JsonSerializer.Serialize(keyed);
    }

    internal Squid.Core.Services.Deployments.Checkpoints.BatchCheckpointState GetOrCreateBatchState(int batchIndex)
    {
        // Atomic under concurrent callers — exactly one state instance per batchIndex
        // survives the race.
        return _batchStates.GetOrAdd(batchIndex, _ => new Squid.Core.Services.Deployments.Checkpoints.BatchCheckpointState());
    }

    internal void MarkTargetCompleted(int batchIndex, int stepId, int machineId, bool failed, bool actionSucceeded = false)
    {
        var state = GetOrCreateBatchState(batchIndex);
        // AddCompleted / AddFailed serialise on the state's internal lock so parallel
        // writers don't corrupt the underlying HashSet. Keyed by (step, machine): a batch can
        // run several steps against the same machine and each completes independently.
        if (failed) state.AddFailed(stepId, machineId);
        else state.AddCompleted(stepId, machineId, actionSucceeded);
    }

    // A checkpoint written before step-keying holds machine-level entries only; they meant "terminal
    // for every step of the batch", so expand them across this batch's steps before anything runs.
    private void ExpandLegacyBatchStates(List<List<DeploymentStepDto>> batches)
    {
        foreach (var (batchIndex, state) in _batchStates)
        {
            if (batchIndex < 0 || batchIndex >= batches.Count) continue;

            state.ExpandLegacy(batches[batchIndex].Select(step => step.Id));
        }
    }

    /// <summary>
    /// P0-3: serialize output variables for the checkpoint, encrypting the
    /// <see cref="VariableDto.Value"/> of any <c>IsSensitive=true</c> entry
    /// before it lands in the JSON column.
    ///
    /// <para><b>Why</b>: pre-fix, sensitive output variables (API keys,
    /// passwords emitted by user scripts via
    /// <c>##squid[setVariable name='X' value='secret' sensitive='True']</c>)
    /// were stored as plaintext in <c>OutputVariablesJson</c>. Anyone with
    /// read access to <c>DeploymentExecutionCheckpoint</c> rows could see
    /// secret values directly — a violation of the "encrypt secrets at rest"
    /// principle the deploy pipeline already follows for other secret
    /// channels (variable sets, account credentials, agent configs).</para>
    ///
    /// <para><b>Scope ID</b>: the <see cref="IVariableEncryptionService"/>
    /// API takes an integer scope ("variableSetId" historically). We pass
    /// <c>ServerTaskId</c> for checkpoint encryption. Note that the V2
    /// envelope (the format always emitted post-P1-B.10) embeds a random
    /// per-payload salt, so the scope ID is advisory on decrypt — security
    /// rests on master-key custody, not on ID isolation. The argument is
    /// preserved for legacy V1 ciphertext compatibility.</para>
    ///
    /// <para><b>Backward compat</b>: <see cref="VariableEncryptionService"/>
    /// detects un-prefixed plaintext on the decrypt path and returns it as-is
    /// (<c>IsValidEncryptedValue</c> guard at line 249). Existing checkpoints
    /// from a pre-fix server still resume cleanly after upgrade — only NEW
    /// writes are encrypted.</para>
    ///
    /// <para>Non-sensitive values stay plaintext intentionally. Operators
    /// inspecting checkpoints to debug stuck deployments need to read
    /// non-secret variables; encrypting them all would block that workflow.
    /// </para>
    ///
    /// <para><b>Which variables</b>: the set the executor actually captured
    /// (<see cref="DeploymentTaskContext.CapturedOutputVariables"/>), NOT a
    /// name-filtered slice of <c>_ctx.Variables</c>. The former predicate
    /// (<c>StartsWith("Squid.Action.")</c>) matched no real output variable —
    /// they are minted as <c>Squid.Action[{step}].Output.{name}</c> with a
    /// bracket — so every resume silently lost them. See
    /// <see cref="Variables.CheckpointOutputVariableSerializer"/>.</para>
    /// </summary>
    private string SerializeOutputVariables()
        => Variables.CheckpointOutputVariableSerializer.Serialize(_ctx.CapturedOutputVariables.CheckpointReady, variableEncryptionService, _ctx.ServerTaskId);

    /// <summary>
    /// Protects a captured output variable for at-rest storage. Held as a method rather than
    /// inlined so both capture sites in this phase — batch completion in <c>ApplyBatchResults</c>
    /// and the restored-set re-seed at the top of <c>ExecuteAsync</c> — apply the same transform
    /// under the same KDF scope.
    /// </summary>
    private VariableDto ProtectForCheckpoint(VariableDto variable)
        => Variables.CheckpointOutputVariableSerializer.EncryptIfSensitive(variable, variableEncryptionService, _ctx.ServerTaskId);

    private void ApplyBatchResults(IEnumerable<StepExecutionResult> results)
    {
        // Phase-6.5: route the per-target output-variable list through the
        // collision-aware merger instead of a blind AddRange. Default mode
        // (Warn) keeps the legacy add-all behaviour and only adds an
        // operator-visible warning; Strict drops colliding incoming writes
        // (first-writer-wins). Pinned by OutputVariableMergerTests.
        var collisionMode = Squid.Message.Hardening.EnforcementModeReader.Read(
            Squid.Core.Services.DeploymentExecution.Variables.OutputVariableMerger.EnforcementEnvVar);

        foreach (var result in results)
        {
            if (result.OutputVariables.Count > 0)
            {
                var mergeOutcome = Squid.Core.Services.DeploymentExecution.Variables.OutputVariableMerger.MergeDetailed(
                    _ctx.Variables, result.OutputVariables, collisionMode);
                _ctx.Variables = mergeOutcome.Merged;

                // Checkpoint exactly what the merge APPENDED to the live list, verbatim and in
                // order. Persisting from this accumulator rather than re-selecting out of
                // _ctx.Variables by name is what keeps resume correct (see
                // CheckpointOutputVariableSerializer), and taking the merge's own append list
                // rather than re-deriving it is what keeps the restored set resolving to the
                // same value the live run resolved. Writes the merge dropped (Strict
                // first-writer-wins) never appear here, so a resume cannot resurrect them.
                _ctx.CapturedOutputVariables.Add(mergeOutcome.Appended, ProtectForCheckpoint);

                Log.Information("[Deploy] Captured {Count} output variables from batch {BatchIndex}", result.OutputVariables.Count, _currentBatchIndex);

                foreach (var v in result.OutputVariables)
                    Log.Debug("[Deploy]   {Name} = {Value}", v.Name, v.IsSensitive ? "***" : v.Value?[..Math.Min(v.Value.Length, 100)]);
            }

            _ctx.FailureEncountered |= result.Failed;
        }
    }

    private class StepExecutionResult
    {
        private readonly object _lock = new();
        public List<VariableDto> OutputVariables { get; } = new();
        public bool Failed { get; set; }
        public bool Executed { get; set; }
        public bool ActionSucceeded { get; set; }

        public void Absorb(StepExecutionResult other)
        {
            lock (_lock)
            {
                OutputVariables.AddRange(other.OutputVariables);
                Failed |= other.Failed;
                Executed |= other.Executed;
            }
        }
    }
}
