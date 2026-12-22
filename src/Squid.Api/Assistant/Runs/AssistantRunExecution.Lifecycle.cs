using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Enums.Assistant;

namespace Squid.Api.Assistant.Runs;

public sealed partial class AssistantRunExecution
{
    // ── Heartbeat ───────────────────────────────────────────────────────────

    private void StartHeartbeat() => _ctx.HeartbeatTask = Task.Run(HeartbeatAsync);

    private async Task StopHeartbeatAsync()
    {
        await _ctx.Heartbeat.CancelAsync();

        try
        {
            await _ctx.HeartbeatTask;
        }
        catch (OperationCanceledException)
        {
            // The heartbeat ends with the run.
        }
    }

    // Renews the lease while the run works. A run the attempt no longer holds, or one a person cancelled, stops the run at once, mid-model-call or mid-tool.
    private async Task HeartbeatAsync()
    {
        while (!_ctx.Heartbeat.IsCancellationRequested)
        {
            await Task.Delay(AssistantRunTimings.Heartbeat, _ctx.Heartbeat.Token).ConfigureAwait(false);

            if (await RenewLeaseAsync().ConfigureAwait(false)) return;
        }
    }

    // True once the run was told to stop.
    private async Task<bool> RenewLeaseAsync()
    {
        try
        {
            var status = await runs.RenewLeaseAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, AssistantRunTimings.Lease, _ctx.Heartbeat.Token).ConfigureAwait(false);

            if (status == null) _ctx.Lost = true;

            if (status == AssistantRunStatus.Cancelling) _ctx.Cancelling = true;

            if (status is null or AssistantRunStatus.Cancelling) await _ctx.Run.CancelAsync().ConfigureAwait(false);

            return status is null or AssistantRunStatus.Cancelling;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Assistant run {RunId} could not renew its lease; trying again", _ctx.Claim.RunId);

            return false;
        }
    }

    // ── Ending ──────────────────────────────────────────────────────────────

    private async Task FinishAsync(RunOutcome outcome)
    {
        _ctx.Heartbeat.Cancel();

        await runs.FinishAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, outcome, CancellationToken.None);
    }

    // The run's last write, whatever stopped it. A worker that lost the run writes nothing, nor does one that met a short database failure (writing the end would fail the same way, and the run is fine): its lease runs out, another worker takes it over, and the takeovers it causes without progress are bounded like any. A worker that is shutting down gives the run back.
    private async Task EndAsync(Exception ex)
    {
        if (_ctx.Lost || ex is AssistantRunLostException or AssistantRunAwaitingApprovalException or AssistantRunHandedToRunnerException) return;

        if (_ctx.WorkerToken.IsCancellationRequested)
        {
            await ReleaseLeaseAsync();

            return;
        }

        if (PostgresTransientFailureClassifier.IsTransient(ex))
        {
            Log.Warning(ex, "Assistant run {RunId} met a short database failure; its lease will run out and another worker takes it over", _ctx.Claim.RunId);

            return;
        }

        try
        {
            await FinishAsync(ex is AssistantRunAlreadyAnsweredException ? new RunOutcome(AssistantRunStatus.Completed) : OutcomeOf(ex));
        }
        catch (Exception writeFailure)
        {
            Log.Error(writeFailure, "Assistant run {RunId} could not write its last state; its lease will run out and it will be taken over", _ctx.Claim.RunId);
        }
    }

    // A worker shutting down gives the run up at once, so another replica takes it over now instead of after the lease: the only write it makes.
    private async Task ReleaseLeaseAsync()
    {
        try
        {
            await runs.ReleaseLeaseAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Assistant run {RunId} could not release its lease on shutdown; it will be taken over when the lease runs out", _ctx.Claim.RunId);
        }
    }

    private RunOutcome OutcomeOf(Exception ex)
    {
        if (_ctx.Cancelling || ex is AssistantRunCancelledException) return new RunOutcome(AssistantRunStatus.Cancelled);

        var failure = _ctx.TimedOut ? new RunFailure(AssistantRunErrorKind.LimitReached, new AssistantRunLimitReachedException($"{_ctx.ArmedRunDuration?.TotalMinutes:0.##} minutes for one run").Message) : AssistantRunErrors.Of(ex);

        if (failure.Kind == AssistantRunErrorKind.Internal) Log.Error(ex, "Assistant run {RunId} failed", _ctx.Claim.RunId);
        else Log.Warning("Assistant run {RunId} failed: {Kind}", _ctx.Claim.RunId, failure.Kind);

        return new RunOutcome(AssistantRunStatus.Failed, failure.Kind, failure.Message);
    }
}
