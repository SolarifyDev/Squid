using System.Data.Common;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Errors;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Settings.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupRunner : IScopedDependency
{
    /// <summary>Takes the run and does what can be done now: publishes, or reads how the deployment ended. Does nothing for a run that is over, waits, or that another server has.</summary>
    Task AdvanceAsync(int runId, CancellationToken ct);
}

public sealed class AppSetupRunner(IAppSetupStore store, IAppSetupDataProvider data, IAppSetupFetcher fetcher, IAppSetupPublisher publisher, IAppSetupVerifier verifier, IRefusalReader refusals, AppSetupSetting setting) : IAppSetupRunner
{
    private static readonly string Owner = $"{System.Environment.MachineName}/{System.Environment.ProcessId}";

    public async Task AdvanceAsync(int runId, CancellationToken ct)
    {
        if (await store.ClaimAsync(runId, Owner, setting.Lease, setting.MaxFailures, ct).ConfigureAwait(false) is not { } claim) return;

        await using var hold = new AppSetupHold(token => store.RenewAsync(runId, claim, setting.Lease, token), setting.Lease, setting.RenewEvery, ct);

        try
        {
            await WorkAsync(runId, claim, hold.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await LetGoAsync(runId, claim, hold, ex, ct).ConfigureAwait(false);
        }
    }

    private async Task WorkAsync(int runId, int claim, CancellationToken ct)
    {
        var state = await data.FindAsync(runId, ct).ConfigureAwait(false);
        var outcome = state.Run.Step == AppSetupStep.Verify ? await verifier.VerifyAsync(state, claim, ct).ConfigureAwait(false) : await PublishAsync(state, claim, ct).ConfigureAwait(false);

        if (outcome != null) await store.FinishAsync(runId, claim, outcome, ct).ConfigureAwait(false);
    }

    // An answer of publishing is final, as it is when the same publish is sent directly. What only says that Squid itself is in trouble is tried again.
    private async Task<AppSetupOutcome> PublishAsync(AppSetupState state, int claim, CancellationToken ct)
    {
        try
        {
            var ready = state.Run.Step == AppSetupStep.Fetch ? await FetchAsync(state.Run, claim, ct).ConfigureAwait(false) : state;

            return ready == null ? null : await publisher.PublishAsync(ready, claim, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ActingPersonLostException or PermissionDeniedException or CrossSpaceAccessDeniedException)
        {
            return AppSetupOutcome.Failed(AppSetupResultCodes.AccessLost, ex.Message);
        }
        catch (AppPublishedMeanwhileException ex)
        {
            return AppSetupOutcome.Failed(AppSetupResultCodes.Superseded, ex.Version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !IsTroubleOfSquid(ex))
        {
            return OutcomeOf(ex, state.Run.Id);
        }
    }

    // The run as it is once what it publishes is stored; null when it is no longer this server's.
    private async Task<AppSetupState> FetchAsync(AppSetupRun run, int claim, CancellationToken ct)
    {
        if (!await fetcher.FetchAsync(run, claim, ct).ConfigureAwait(false)) return null;

        return await data.FindAsync(run.Id, ct).ConfigureAwait(false);
    }

    // A fault in Squid's own code is no answer: it would only fail again, and its text is for the log.
    private AppSetupOutcome OutcomeOf(Exception ex, int runId)
    {
        if (AboutVariables(ex) is { } reason)
        {
            Log.Warning("App setup: run {RunId} was not published because of its variables ({Error})", runId, ex.GetType().Name);

            return AppSetupOutcome.Refused(ex, reason);
        }

        if (ex is PublicValuesNotConfirmedException) return AppSetupOutcome.Failed(AppSetupResultCodes.PublicValuesNotConfirmed, ex.Message);
        if (ex is StepsChangedByHandException steps) return AppSetupOutcome.Failed(AppSetupResultCodes.StepsChangedByHand, steps.Names);
        if (ex is ReleaseWithoutSettingsException without) return AppSetupOutcome.Failed(AppSetupResultCodes.ReleaseWithoutSettings, without.Missing);
        if (ex is PackageScriptsNotRunException scripts) return AppSetupOutcome.Failed(AppSetupResultCodes.PackageScriptsNotRun, scripts.FileNames);

        if (ex is AppSourceAccessException access)
        {
            Log.Information("App setup: run {RunId} could not read its repository ({Code})", runId, access.Code);

            return AppSetupOutcome.Failed(access.Code, access.Message);
        }

        if (ex is GitSourceException or AppSetupSourceEmptyException)
        {
            Log.Information("App setup: run {RunId} found nothing to publish at its address ({Reason})", runId, (ex as GitSourceException)?.Kind.ToString() ?? "Empty");

            return AppSetupOutcome.Failed(AppSetupResultCodes.SourceUnusable, ex.Message);
        }

        if (refusals.Read(ex) is { } answer)
        {
            Log.Information(ex, "App setup: publishing run {RunId} was refused", runId);

            return AppSetupOutcome.Refused(ex, answer);
        }

        Log.Error(ex, "App setup: publishing run {RunId} ended in an unexpected error", runId);

        return AppSetupOutcome.Failed(AppSetupResultCodes.UnexpectedError, "Squid ran into an unexpected error while it published this version. Its log says more.");
    }

    // Whoever sees the app reads how its run ended, and they may not be allowed to see its variables: neither the answer nor the log says which one it was.
    private static string AboutVariables(Exception ex) => ex is AppVariableRefusedException
        ? "The variables given with this publish do not fit the ones the app has: one has no value yet, or was set on the project's Variables page for more than this environment. Look there, then publish again."
        : null;

    private static bool IsTroubleOfSquid(Exception ex) => PostgresTransientFailureClassifier.IsTransient(ex) || ex is DbException or DbUpdateException or IOException or HttpRequestException;

    // A run this server no longer holds is left alone, whoever ended that. One that is let go is queued, and the next sweep has it continued.
    private async Task LetGoAsync(int runId, int claim, AppSetupHold hold, Exception ex, CancellationToken ct)
    {
        if (hold.IsLost)
        {
            Log.Information(ex, "App setup: run {RunId} is no longer held by this server (cancelled, waiting, finished or taken over)", runId);
            return;
        }

        var isStopping = ct.IsCancellationRequested;

        if (!isStopping) Log.Error(ex, "App setup: run {RunId} failed on this server and is tried again", runId);

        await store.ReleaseAsync(runId, claim, !isStopping).ConfigureAwait(false);
    }
}
