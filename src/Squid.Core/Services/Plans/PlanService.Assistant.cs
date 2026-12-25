using Squid.Core.Services.Assistant.Writes.Exceptions;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

public partial class PlanService
{
    // The in-product assistant may preview and explain any plan; this says, for the ones it cannot apply, why. Nothing for anyone else.
    private List<PlanIssueDto> AssistantRefusals()
    {
        if (origin.Current != CallerOrigin.Assistant) return [];

        return _ctx.Previews.Select(RefusalOf).OfType<PlanIssueDto>().ToList();
    }

    private PlanIssueDto RefusalOf(PlanOperationPreviewDto preview)
    {
        try
        {
            assistantWrites.EnsureMayApply(preview.OperationId, preview.RiskReasons);

            return null;
        }
        catch (AssistantWriteRefusedException refusal)
        {
            return PlanIssues.Single(refusal);
        }
    }

    // The assistant applies only what its write policy lists, never in a protected environment: checked before anything is asked of a person,
    // so a refused plan leaves no approval behind. The operation ids are checked first; the protected environments need the summaries.
    private async Task EnsureAssistantMayApplyAsync(CancellationToken ct)
    {
        if (origin.Current != CallerOrigin.Assistant) return;

        foreach (var operation in _ctx.Operations) assistantWrites.EnsureMayApply(operation.OperationId, []);

        var summaries = await SummariesAsync(ct).ConfigureAwait(false);

        foreach (var summary in summaries) assistantWrites.EnsureMayApply(summary.OperationId, summary.RiskReasons);
    }
}
