using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Release;

public partial class ReleaseService
{
    // ── Preview ─────────────────────────────────────────────────────────────

    /// <summary>
    /// What creating the release would store, worked out as creating it works it out, with every refusal creating it would make before it writes (no
    /// version, no package version, a version the channel already has, a selection the channel's rules refuse) listed as a problem. Writes nothing. A
    /// missing or mismatched project or channel throws, as creating it does.
    /// </summary>
    public async Task<ReleasePreviewDto> PreviewCreateReleaseAsync(CreateReleaseCommand command, ReleaseDraftOptions options, CancellationToken cancellationToken = default)
    {
        var draft = await _releaseDraftResolver.ResolveAsync(command, options, cancellationToken).ConfigureAwait(false);
        var completed = ReleaseDraftResolver.Complete(command, draft.Preview);

        if (draft.Channel == null) return draft.Preview;

        await DescribeLifecycleAsync(draft.Preview, cancellationToken).ConfigureAwait(false);
        await CollectChannelRuleRefusalAsync(draft, completed, cancellationToken).ConfigureAwait(false);
        await CollectVersionRefusalAsync(draft.Preview, completed, cancellationToken).ConfigureAwait(false);
        await CollectPublicValueRefusalAsync(draft, completed, options, cancellationToken).ConfigureAwait(false);

        return draft.Preview;
    }

    private async Task DescribeLifecycleAsync(ReleasePreviewDto preview, CancellationToken cancellationToken)
    {
        var lifecycle = await _lifecycleResolver.ResolveLifecycleAsync(preview.ProjectId, preview.ChannelId, cancellationToken).ConfigureAwait(false);

        preview.LifecycleId = lifecycle.Id;
        preview.LifecycleName = lifecycle.Name;
    }

    private async Task CollectChannelRuleRefusalAsync(ReleaseDraft draft, CreateReleaseCommand completed, CancellationToken cancellationToken)
    {
        try
        {
            await EnsureChannelRulesAsync(completed, draft.Project, cancellationToken).ConfigureAwait(false);
        }
        catch (CreateReleaseAssertionException ex)
        {
            draft.Preview.Problems.Add(ProblemOf(ex));
        }
    }

    private async Task CollectVersionRefusalAsync(ReleasePreviewDto preview, CreateReleaseCommand completed, CancellationToken cancellationToken)
    {
        if (preview.VersionSource is ReleaseVersionSource.Missing or ReleaseVersionSource.FromEarlierOperation) return;

        try
        {
            await EnsureVersionIsNewAsync(completed, cancellationToken).ConfigureAwait(false);
        }
        catch (ReleaseDuplicateVersionException ex)
        {
            preview.Problems.Add(ProblemOf(ex));
        }
    }

    // Versions an earlier operation decides are looked at when the plan is applied.
    private async Task CollectPublicValueRefusalAsync(ReleaseDraft draft, CreateReleaseCommand completed, ReleaseDraftOptions options, CancellationToken cancellationToken)
    {
        if (draft.Preview.PackagesFromEarlierOperation) return;

        try
        {
            await _publicValues.EnsureConfirmedAsync(draft.Project, completed, options?.AskedPackageSha256, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PublicValuesNotConfirmedException or RecipeInputInvalidException or ReleaseBuiltVersionUnknownException)
        {
            var kind = ex is PublicValuesNotConfirmedException ? ReleasePreviewProblemKind.PublicValuesNotConfirmed : ReleasePreviewProblemKind.Rejected;

            draft.Preview.Problems.Add(new ReleasePreviewProblemDto { Kind = kind, Field = nameof(CreateReleaseCommand.SelectedPackages), Message = ex.Message });
        }
    }

    private static ReleasePreviewProblemDto ProblemOf(CreateReleaseAssertionException exception) => exception switch
    {
        ReleaseDuplicateVersionException duplicate => new ReleasePreviewProblemDto { Kind = ReleasePreviewProblemKind.VersionExists, Field = nameof(CreateReleaseCommand.Version), Message = DuplicateVersionMessage(duplicate) },
        ReleaseVersionRuleViolationException => new ReleasePreviewProblemDto { Kind = ReleasePreviewProblemKind.ChannelRuleViolation, Field = nameof(CreateReleaseCommand.SelectedPackages), Message = exception.Message },
        _ => new ReleasePreviewProblemDto { Kind = ReleasePreviewProblemKind.Rejected, Message = exception.Message }
    };

    // The exception's own sentence is a pinned REST answer and stays as it is; the preview adds which release holds the version and what to do with it.
    private static string DuplicateVersionMessage(ReleaseDuplicateVersionException duplicate) => duplicate.ExistingReleaseId is not { } id ? duplicate.Message : $"{duplicate.Message}; that is release {id}. To deploy that version, deploy release {id}; do not create it again.";

    // ── Worked out or refused ───────────────────────────────────────────────

    // A version the request left out and Squid could not work out refuses the release before anything is written, whoever asks.
    private static void EnsureVersionWorkedOut(ReleasePreviewDto preview)
    {
        if (preview.VersionSource == ReleaseVersionSource.Missing)
            throw new ReleaseVersionRequiredException(preview.ProjectId, preview.ChannelId, preview.Problems.First(p => p.Kind == ReleasePreviewProblemKind.VersionRequired).Message);
    }

    // An AI agent's own request is refused when a package step got no version: it was told so by the preview. Anyone else's keeps today's behaviour.
    private static void EnsurePackagesWorkedOutForAgent(ReleasePreviewDto preview, bool agentCall)
    {
        var unresolved = PackageProblems(preview).Select(p => p.Message).ToList();

        if (agentCall && unresolved.Count > 0)
            throw new ReleasePackageVersionsUnresolvedException(unresolved);
    }

    // Anyone else's release stores no selection for such a step, as it always did; the step is logged and answered as a warning. Null when none.
    private static IReadOnlyList<SquidWarning> WarnUnresolvedPackages(ReleasePreviewDto preview)
    {
        var warnings = PackageProblems(preview).Select(p => new SquidWarning(p.Field, p.ActionName, p.Message)).ToList();

        foreach (var warning in warnings) Log.Warning("[Release] Project {ProjectId}: storing no package version for step {ActionName}: {Reason}", preview.ProjectId, warning.Key, warning.Message);

        return warnings.Count == 0 ? null : warnings;
    }

    private static IEnumerable<ReleasePreviewProblemDto> PackageProblems(ReleasePreviewDto preview) => preview.Problems.Where(p => p.Kind is ReleasePreviewProblemKind.PackageVersionNotFound or ReleasePreviewProblemKind.FeedUnreachable);

    /// <summary>Whether <paramref name="message"/> is an AI agent's own call: the caller is an AI agent and it is the call submitted, not one a handler sends in turn.</summary>
    private bool IsAgentCall(object message) => _origin.IsAiAgent && _callContext.IsSubmitted(message);
}
