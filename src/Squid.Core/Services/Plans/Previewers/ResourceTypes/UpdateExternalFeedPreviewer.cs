using Squid.Core.Services.ResourceTypes;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans.Previewers.ResourceTypes;

/// <summary>
/// A feed edit's preview. For an AI agent, the feed type catalog check the handler runs right before it saves (it compares the edit with the stored
/// feed, tolerating what that feed already had, so the message validator cannot), each refusal a <c>ValidationFailed</c> blocker on the same
/// field the apply would refuse.
/// </summary>
public sealed class UpdateExternalFeedPreviewer(IResourceTypeService resourceTypes) : OperationPreviewer<UpdateExternalFeedCommand>
{
    protected override async Task<IReadOnlyCollection<int>> PreviewCommandAsync(UpdateExternalFeedCommand command, PlanOperationPreviewDto preview, CancellationToken ct)
    {
        var errors = await resourceTypes.AgentErrorsAsync(command, ct).ConfigureAwait(false);

        preview.Blockers.AddRange(errors.Select(e => new PlanIssueDto { Code = PlanIssueCodes.ValidationFailed, Field = e.Field, Message = e.Message }));

        return [];
    }
}
