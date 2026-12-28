using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Publishing.OwnSteps;

/// <summary>Sees to it that publishing never replaces what a person changed in an app's steps without anybody having decided that.</summary>
public interface IOwnStepsGuard : IScopedDependency
{
    /// <summary>The steps of the app as they are now; null when publishing never finished making them.</summary>
    Task<OwnStepsReview> ReviewAsync(ProjectEntity project, int feedId, IReadOnlyCollection<string> askedRoles, CancellationToken ct);

    /// <summary>What becomes of the steps with this answer. Throws when they may not be replaced although the answer says so.</summary>
    Task<OwnStepsDecision> DecideAsync(OwnStepsReview review, OwnStepsAnswer answer, CancellationToken ct);

    /// <summary>For work that is done later, when nobody can be asked any more: throws when the steps are others than these, or when no person is behind the call. False when there are none yet, so that nothing was agreed to.</summary>
    Task<bool> EnsureReplaceableAsync(ProjectEntity project, string stepsSha256, CancellationToken ct);

    Task<ChangedSteps> DescribeAsync(OwnStepsReview review, int projectId, StepsQuestion question, CancellationToken ct);
}

/// <summary>What the caller says about the steps, and the recipe the version is published with. For a preview nobody has to be a person: whoever approves the plan is one.</summary>
public sealed record OwnStepsAnswer(int ProjectId, string RecipeKind, string Steps, string StepsSha256, bool IsPreview);

/// <summary>Kept, replaced, or neither: then <paramref name="Open"/> is what has to be asked before they are replaced, null when they are as publishing made them.</summary>
public sealed record OwnStepsDecision(bool Keeps, bool Replaces, ChangedSteps Open);

public sealed class OwnStepsGuard(IDeploymentSnapshotService snapshots, IReleaseDataProvider releases, IPersonBehindCall person) : IOwnStepsGuard
{
    private static readonly OwnStepsDecision AsMade = new(false, false, null);

    public async Task<OwnStepsReview> ReviewAsync(ProjectEntity project, int feedId, IReadOnlyCollection<string> askedRoles, CancellationToken ct)
    {
        var marker = PublishedProjectMarker.TryParse(project.Json);

        if (string.IsNullOrEmpty(marker?.PlanHash)) return null;

        var process = await snapshots.CaptureProjectProcessAsync(project.DeploymentProcessId, ct).ConfigureAwait(false);

        return new OwnStepsReview(marker, process, OwnStepsComparison.AreAsMade(marker, OwnStepsReader.Of(process), feedId, askedRoles));
    }

    public async Task<OwnStepsDecision> DecideAsync(OwnStepsReview review, OwnStepsAnswer answer, CancellationToken ct)
    {
        if (review is not { AreChanged: true }) return AsMade;

        if (answer.Steps == PublishStepsAnswers.Replace)
        {
            await EnsureReplaceableAsync(review, answer, ct).ConfigureAwait(false);

            return new OwnStepsDecision(false, true, null);
        }

        // Steps made for another kind of app would deploy this version wrongly, whoever wants to keep them.
        if (review.Marker.Recipe != answer.RecipeKind) return await AskAsync(review, answer, StepsQuestion.OtherRecipe, ct).ConfigureAwait(false);

        if (review.AreKept || answer.Steps == PublishStepsAnswers.Keep) return new OwnStepsDecision(true, false, null);

        return await AskAsync(review, answer, StepsQuestion.KeepOrReplace, ct).ConfigureAwait(false);
    }

    public async Task<bool> EnsureReplaceableAsync(ProjectEntity project, string stepsSha256, CancellationToken ct)
    {
        if (await ReviewAsync(project, 0, [], ct).ConfigureAwait(false) is not { } review) return false;

        await EnsureReplaceableAsync(review, new OwnStepsAnswer(project.Id, null, PublishStepsAnswers.Replace, stepsSha256, false), ct).ConfigureAwait(false);

        return true;
    }

    private async Task EnsureReplaceableAsync(OwnStepsReview review, OwnStepsAnswer answer, CancellationToken ct)
    {
        if (!string.Equals(answer.StepsSha256, review.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new StepsChangedByHandException(await DescribeAsync(review, answer.ProjectId, StepsQuestion.ChangedSince, ct).ConfigureAwait(false));

        if (!answer.IsPreview && !person.IsThere)
            throw new StepsChangedByHandException(await DescribeAsync(review, answer.ProjectId, StepsQuestion.NeedsAPerson, ct).ConfigureAwait(false));
    }

    private async Task<OwnStepsDecision> AskAsync(OwnStepsReview review, OwnStepsAnswer answer, StepsQuestion question, CancellationToken ct) => new(false, false, await DescribeAsync(review, answer.ProjectId, question, ct).ConfigureAwait(false));

    public async Task<ChangedSteps> DescribeAsync(OwnStepsReview review, int projectId, StepsQuestion question, CancellationToken ct) => new()
    {
        Names = review.Names,
        Sha256 = review.Sha256,
        VersionWithThem = await FindVersionWithThemAsync(review, projectId, ct).ConfigureAwait(false),
        Question = question
    };

    private async Task<string> FindVersionWithThemAsync(OwnStepsReview review, int projectId, CancellationToken ct)
    {
        if (review.Steps.Count == 0) return null;

        var (_, newest) = await releases.GetReleasesAsync(1, 1, projectId, cancellationToken: ct).ConfigureAwait(false);

        if (newest.FirstOrDefault() is not { } release) return null;

        var process = await snapshots.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, ct).ConfigureAwait(false);

        return OwnStepsComparison.Sha256(OwnStepsReader.Of(process.Data)) == review.Sha256 ? release.Version : null;
    }
}
