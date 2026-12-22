using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Plans;

namespace Squid.Api.Assistant.Runs;

/// <summary>How an approval a run waited for was answered, when the run was taken up again.</summary>
public enum AssistantApprovalOutcome
{
    Approved,
    Rejected,
    Expired
}

/// <summary>
/// The pure rules of a run that waits for a person's approval: when an apply's refusal makes the run wait (the refusal is ConfirmationRequired AND the pending approval is the one this run asked for), what the
/// placeholder and the final tool result say, how a stored approval maps to an outcome, and the payloads of the two events. The confirmation in an event is always the server's own summary from the approval row.
/// </summary>
public static class AssistantApprovalWait
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    /// <summary>The id of the plan whose apply <paramref name="result"/> refused for want of a person's confirmation; null when the call was not an apply or the refusal was something else.</summary>
    public static string RefusedPlanId(string toolName, AssistantToolResult result)
    {
        if (toolName != McpTools.ApplyPlan || !result.IsError || string.IsNullOrEmpty(result.StructuredJson)) return null;

        var structured = ParseObject(result.StructuredJson);

        if (structured?["errorKind"]?.GetValue<string>() != PlanConfirmationRequiredException.ErrorKind) return null;

        return structured["data"]?["planId"]?.GetValue<string>();
    }

    /// <summary>True when <paramref name="approval"/> is still pending and was asked for by <paramref name="runId"/>: only then is there someone to wait for, and a run to wake.</summary>
    public static bool IsWaitedOnBy(PlanApprovalDto approval, Guid runId) => approval is { Status: PlanApprovalStatus.Pending } && approval.RunId == runId;

    /// <summary>Approved, and Consumed (an earlier attempt of this run applied it before it could write that down), mean the person said yes; a pending approval found after the wait is over has expired.</summary>
    public static AssistantApprovalOutcome OutcomeOf(PlanApprovalStatus? status) => status switch
    {
        PlanApprovalStatus.Approved or PlanApprovalStatus.Consumed => AssistantApprovalOutcome.Approved,
        PlanApprovalStatus.Rejected => AssistantApprovalOutcome.Rejected,
        _ => AssistantApprovalOutcome.Expired
    };

    public static string OutcomeName(AssistantApprovalOutcome outcome) => outcome.ToString().ToLowerInvariant();

    public static string WaitingText(string planId) => $"Waiting for the person to approve plan {planId} in Squid. Nothing has been applied yet; this result is replaced when they decide.";

    public static string SkippedText() => "Not run: an earlier call of this turn is waiting for the person's approval. Ask again after it is decided, if it is still needed.";

    /// <summary>What the model is told when no apply happened; null for an approval, whose result is the apply's own.</summary>
    public static string NotAppliedText(AssistantApprovalOutcome outcome) => outcome switch
    {
        AssistantApprovalOutcome.Rejected => "The person rejected this plan, so nothing was applied. Do not apply it again unless they ask you to.",
        AssistantApprovalOutcome.Expired => "The approval expired before anyone decided, so nothing was applied. Tell the person; if they still want it, preview a new plan.",
        _ => null
    };

    /// <summary>What a person's own computer is told when the approval it waited for was answered: the server's own account (the apply's own result for a yes), never the runner's or the model's.</summary>
    public static string RunnerInput(AssistantApprovalOutcome outcome, string planId, string resultText) => outcome switch
    {
        AssistantApprovalOutcome.Approved => $"The person approved plan {planId} in Squid, and Squid applied it. What the apply answered:\n{resultText}",
        _ => $"About plan {planId}: {NotAppliedText(outcome)}"
    };

    public static string RequestedPayload(AwaitingApproval awaiting, PlanConfirmationDto confirmation) => JsonSerializer.Serialize(new { planId = awaiting.PlanId, toolCallId = awaiting.ToolCallId, expiresAt = awaiting.Until, confirmation = JsonSerializer.SerializeToNode(confirmation, Json) });

    /// <summary>Only the plan and the outcome, nothing that differs between attempts: a run taken over mid-settlement writes this event again, and a client keys it by <c>planId</c> and <c>outcome</c>.</summary>
    public static string DecidedPayload(string planId, AssistantApprovalOutcome outcome) => JsonSerializer.Serialize(new { planId, outcome = OutcomeName(outcome) });

    private static JsonObject ParseObject(string json)
    {
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
