using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.OctopusImport;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;
using Squid.Message.Requests.OctopusImport;

namespace Squid.Core.Services.OctopusImport;

/// <summary>Waits for the import of the caller's own session to end, whichever server runs it.</summary>
public interface IOctopusImportWaiter : IScopedDependency
{
    Task<OctopusImportRunDto> WaitAsync(WaitOctopusImportRequest request, CancellationToken ct);
}

public sealed class OctopusImportWaiter(IOctopusImportPulses pulses, ICallWaiter waiter, ICurrentUser currentUser, OctopusImportWaitSetting setting) : IOctopusImportWaiter
{
    public Task<OctopusImportRunDto> WaitAsync(WaitOctopusImportRequest request, CancellationToken ct)
    {
        var key = KeyOf(request);

        return waiter.WaitAsync(new CallWait<OctopusImportRunDto>(LiveTopic.OctopusImport(request.SessionId), look => LookAsync(key, request.AfterAttemptId, look), import => import.State == OctopusImportRunState.Finished)
        {
            Describe = Describe,
            HasBegun = import => import.State != OctopusImportRunState.NotStarted,
            Asked = TimeSpan.FromSeconds(Math.Clamp(request.WaitSeconds, WaitOctopusImportRequest.MinWaitSeconds, WaitOctopusImportRequest.MaxWaitSeconds)),
            InServer = TimeSpan.FromMinutes(setting.InServerWaitMinutes)
        }, ct);
    }

    private OctopusImportPulseKey KeyOf(WaitOctopusImportRequest request)
    {
        var spaceId = request.SpaceId ?? throw new UnauthorizedAccessException("Waiting for an Octopus import requires destination space context.");
        var ownerUserId = currentUser.Id ?? throw new UnauthorizedAccessException("Waiting for an Octopus import requires a signed-in user.");

        return new OctopusImportPulseKey(request.SessionId, spaceId, ownerUserId);
    }

    private async Task<OctopusImportRunDto> LookAsync(OctopusImportPulseKey key, Guid? after, CancellationToken ct)
    {
        var session = await pulses.ReadAsync(key, ct).ConfigureAwait(false);
        var answer = new OctopusImportRunDto { SessionId = session.SessionId, State = StateOf(session, after), SessionState = session.State, AfterAttemptId = after };

        if (answer.State == OctopusImportRunState.Running) AddProgress(answer, session.ConfirmationProgress);
        if (answer.State == OctopusImportRunState.Finished) AddOutcome(answer, session);

        return answer;
    }

    // A session that is Validated again with a failure ended an attempt, unless it is the failure the caller already knows: then the next attempt has not begun.
    internal static OctopusImportRunState StateOf(OctopusImportSessionDto session, Guid? after)
    {
        if (OctopusImportSessionStateMachine.IsTerminal(session.State)) return OctopusImportRunState.Finished;
        if (session.State == OctopusImportSessionState.Importing) return OctopusImportRunState.Running;

        return session.LastConfirmationFailure is { } failure && failure.AttemptId != after ? OctopusImportRunState.Finished : OctopusImportRunState.NotStarted;
    }

    private static void AddProgress(OctopusImportRunDto answer, OctopusImportConfirmationProgressDto progress)
    {
        if (progress == null) return;

        answer.Stage = progress.Stage;
        answer.ItemsDone = progress.ItemsDone;
        answer.ItemsTotal = progress.ItemsTotal;
        answer.CurrentItem = NameOf(progress.Current);
    }

    private void AddOutcome(OctopusImportRunDto answer, OctopusImportSessionDto session)
    {
        var failure = session.LastConfirmationFailure;
        var problems = failure != null ? OctopusImportBlockerSummaryBuilder.Build(failure.Diagnostics) : OctopusImportBlockerSummaryBuilder.Build(session.Result);

        answer.FailedAttemptId = failure?.AttemptId;
        answer.Problems = problems.BlockingReasons.Take(setting.MaxProblems).Select(Cleaned).ToList();

        // A result beside a failure is the one of an attempt before it.
        if (failure != null || session.Result == null) return;

        answer.Outcomes = session.Result.Resources.GroupBy(resource => resource.OutcomeState).ToDictionary(outcome => outcome.Key, outcome => outcome.Count());
        answer.MissingSecrets = session.Result.MissingSensitiveValues.Count;
    }

    private static OctopusImportBlockingReasonDto Cleaned(OctopusImportBlockingReasonDto reason) => new() { Code = PersonText.Value(reason.Code), Message = PersonText.LongValue(reason.Message), OccurrenceCount = reason.OccurrenceCount, AffectedResourceCount = reason.AffectedResourceCount };

    private static string NameOf(OctopusImportConfirmationItemDto item)
    {
        if (item == null) return null;

        var name = PersonText.Line($"{item.Kind} {item.Name}");

        return string.IsNullOrWhiteSpace(item.ProjectName) || item.ProjectName == item.Name ? name : $"{name} ({PersonText.Value(item.ProjectName)})";
    }

    private static string Describe(OctopusImportRunDto import)
    {
        if (import.State == OctopusImportRunState.NotStarted) return "The Octopus import has not started yet";

        var doing = import.Stage switch
        {
            null or OctopusImportConfirmationStage.Validating => "checking the plan",
            OctopusImportConfirmationStage.WaitingForSpaceLock => "waiting for another import into this space",
            OctopusImportConfirmationStage.FillingSecrets => "filling in secrets",
            OctopusImportConfirmationStage.RecordingSourceMap => "recording where each item came from",
            OctopusImportConfirmationStage.Importing => $"{import.ItemsDone} of {import.ItemsTotal} items{(import.CurrentItem == null ? string.Empty : $" — {import.CurrentItem}")}",
            _ => "saving"
        };

        return $"Importing from Octopus: {doing}";
    }
}
