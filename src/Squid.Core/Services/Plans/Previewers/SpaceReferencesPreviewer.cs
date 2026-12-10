using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers;

/// <summary>
/// The preview of a save whose service refuses a reference to a resource of another space (a project's group or lifecycle, a channel's
/// project or lifecycle): the service's own same-space check, run on the command as the plan's space filled it, its refusal a
/// <c>ReferencesOutsideSpace</c> blocker, as the apply would refuse it. The dry run stops before the service, so without it such a save
/// previews ready and fails only at apply.
/// </summary>
public abstract class SpaceReferencesPreviewer<TCommand> : OperationPreviewer<TCommand> where TCommand : ICommand
{
    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(TCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        try
        {
            await EnsureReferencesInSpaceAsync(command, ct).ConfigureAwait(false);
        }
        catch (ReferencesOutsideSpaceException outside)
        {
            preview.Blockers.AddRange(PlanIssues.Of(outside, []).Blockers);
        }

        return [];
    }

    /// <summary>The service's check of <paramref name="command"/>; throws <see cref="ReferencesOutsideSpaceException"/> as the save would.</summary>
    protected abstract Task EnsureReferencesInSpaceAsync(TCommand command, CancellationToken ct);
}
