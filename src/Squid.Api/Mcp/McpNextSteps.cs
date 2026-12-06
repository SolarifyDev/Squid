using System.Net;
using Squid.Api.Errors;
using Squid.Api.Mcp.Exceptions;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Idempotency.Exceptions;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// The one line an AI agent reads after a failed tool call to decide what to do next, from the error envelope (<see cref="SquidErrorResponses"/>):
/// its error kind first, then its status code. Every failure has one.
/// </summary>
public static class McpNextSteps
{
    public const string TellTheUser = "A person must do this in Squid; tell the user, and do not retry.";

    public const string PreviewFirst = "This operation changes state: preview it with squid_preview_plan (or a squid_plan_* tool), then apply the plan with squid_apply_plan.";

    public const string PreviewAgain = "Preview the same operations again (squid_preview_plan, or the squid_plan_* tool you used), then apply the new plan with squid_apply_plan.";

    /// <summary>
    /// A retry of an apply under the key derived from its token that no longer matches what was stored: the plan was already applied with the
    /// confirmation it got then (when Squid asked the person, the model cannot send that answer again). Its result stands.
    /// </summary>
    public const string AlreadyApplied = "This plan was already applied, with the confirmation it got then (which this call does not repeat). Do not apply it again: follow a deployment with squid_wait_task (its taskId was in the first result) or read what it created with the list tools.";

    public static string For(SquidResponse envelope, Exception exception) => ForErrorKind(envelope, exception) ?? ForStatus(envelope);

    /// <summary>What to do after an apply: follow what it started, or, when an operation failed or the call was interrupted, resume it with a new key.</summary>
    public static string ForApplied(ApplyPlanResultDto applied) => applied.Status switch
    {
        PlanApplyStatus.Applied => "Applied. Follow a deployment it started with squid_wait_task (taskId in that operation's data), and tell the user what it is doing.",
        PlanApplyStatus.Interrupted => "The apply was interrupted; what ran stays applied. To resume, call squid_apply_plan again with the same arguments and a new idempotencyKey.",
        _ => "An operation failed (see its errors) and the ones after it did not run; what ran before it stays applied. Calling again with the same arguments answers this same result: fix the cause, then call squid_apply_plan with the same arguments and a new idempotencyKey to resume, or preview the plan again."
    };

    /// <summary>What to do after reading data that runs on (a task, or a wait on one): follow it until it finishes, then report how it ended. Null for other data.</summary>
    public static string ForRead(object data) => data switch
    {
        ServerTaskProgressUpdateDto update => ForProgress(update),
        ServerTaskSummaryDto task => ForTask(task),
        _ => null
    };

    private static string ForTask(ServerTaskSummaryDto task) => task.IsCompleted ? Finished(task.State) : $"The task is {task.State}: follow it with squid_wait_task (taskId {task.Id}) and tell the user what it is doing.";

    // Lines left over come first (the next call answers at once); a task waiting for a person will not move on its own.
    private static string ForProgress(ServerTaskProgressUpdateDto update)
    {
        if (update.HasMoreLines) return $"More lines follow: call squid_wait_task again with {CursorOf(update)}.";

        if (update.IsCompleted) return Finished(update.State);

        if (update.HasPendingInterruptions) return $"The task waits for a person (a manual intervention or a failure to decide): tell the user to answer it in Squid, then call squid_wait_task again with {CursorOf(update)}.";

        if (IsPaused(update.State)) return $"The task is paused and will not move until a person resumes it in Squid (or the server resumes it after a restart): tell the user. Wait less often: call squid_wait_task again with {CursorOf(update)} and waitSeconds 25 only while the user wants you to follow it.";

        return $"Tell the user what the task is doing, then call squid_wait_task again with {CursorOf(update)}.";
    }

    private static bool IsPaused(string state) => string.Equals(state, Squid.Core.Services.Deployments.ServerTask.TaskState.Paused, StringComparison.OrdinalIgnoreCase);

    private static string CursorOf(ServerTaskProgressUpdateDto update) => update.NextSequenceNumber is { } cursor ? $"afterSequenceNumber {cursor}" : "no afterSequenceNumber";

    private static string Finished(string state) => $"The task finished: {state}. Tell the user how it ended (the log lines say why when it failed); do not wait for it again.";

    /// <summary>What to do with a plan just previewed: fix its blockers, or apply it (a High plan only once a person confirms it).</summary>
    public static string ForPlan(PlanDto plan)
    {
        if (plan.SecretsNeeded.Count > 0) return EnterSecrets(plan);

        if (plan.Token == null) return "Nothing changed. The plan has blockers (see each operation's blockers): fix the operations and preview again.";

        var apply = $"Nothing changed yet. To apply it, call squid_apply_plan with the arguments in {McpToolResults.ApplyWithProperty}, exactly as given, before {plan.ExpiresAt?.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC.";

        return plan.RequiresConfirmation ? $"{apply} The plan is {plan.Risk} risk: a person must confirm it, and squid_apply_plan will say how." : apply;
    }

    /// <summary>A plan that waits for secrets: a person enters each on its Squid page, never in the conversation.</summary>
    public static string EnterSecrets(PlanDto plan) => $"Nothing changed. The plan needs {plan.SecretsNeeded.Count} secret(s) that a person enters in Squid, never in this conversation: ask the user to {WhereToEnter(plan)} and enter it there. Do not ask them for the value. Once they say they did, call squid_preview_plan with the arguments in {McpToolResults.PreviewAgainWithProperty}.";

    // A full link when Squid knows its own address; otherwise the page's path in Squid, and why there is no full link.
    private static string WhereToEnter(PlanDto plan)
    {
        var pages = string.Join(", ", plan.SecretsNeeded.Select(n => $"{n.Url} ({PersonText.Value(n.Label)}, slot {n.SlotId})"));

        return plan.SecretsNeeded.All(n => McpToolInvoker.IsWebLink(n.Url)) ? $"open {pages}" : $"open Squid in their browser at {pages} (Squid cannot give a full link: {McpToolResults.ExternalUrlMissing})";
    }

    public const string UseASecretSlot = "Never put a secret in a tool argument: where a password, key or token goes, put {\"$secret\":\"new\",\"label\":\"<what it is>\"} and Squid asks the user for it on its own page (or {\"$secret\":\"generate\"} to have Squid make one up). Call again without the value.";

    // The resend path: the agent shows the summary to the person, and applies only on their yes.
    private static string ConfirmFirst(PlanConfirmationRequiredException exception) => $"Show this summary to the user and ask them whether to apply the plan. Only if they confirm, call squid_apply_plan again with the same arguments and confirmedPlanId \"{exception?.Confirmation.PlanId}\". If they do not, do not apply it.";

    private static string ForErrorKind(SquidResponse envelope, Exception exception) => envelope.ErrorKind switch
    {
        HumanOnlyOperationException.ErrorKind or NotAvailableToAiAgentsException.ErrorKind or InteractiveSessionRequiredException.ErrorKind => TellTheUser,
        AiAgentAccessDisabledException.ErrorKind => "AI agents are disabled in this space; tell the user, and do not retry.",
        AiAgentWritesDisabledException.ErrorKind => "AI agents may only read in this space; tell the user, and do not retry the change.",
        AiAgentSpaceUnresolvedException.ErrorKind => "Pass spaceId (squid_get_context lists your spaces), then call again.",
        PlanRequiredException.ErrorKind or IdempotencyKeyRequiredException.ErrorKind or OperationChangesStateException.ErrorKind => PreviewFirst,
        SecretInPlainArgumentException.ErrorKind => UseASecretSlot,
        PlanIssueCodes.SecretNotAllowed => "Put {\"$secret\": …} only where a password, key or token goes (squid_describe_operation marks secret fields); put other values in as they are, then call again.",
        PlanConfirmationRequiredException.ErrorKind => ConfirmFirst(exception as PlanConfirmationRequiredException),
        PlanDriftedException.ErrorKind or PlanExpiredException.ErrorKind or PlanRequestMismatchException.ErrorKind or PlanTokenInvalidException.ErrorKind => PreviewAgain,
        McpRequestStateInvalidException.ErrorKind => "The confirmation could not be verified (it expired, or was for another plan or caller) and nothing ran; call squid_apply_plan again with the same arguments to ask again.",
        IdempotencyKeyReusedException.ErrorKind => "This idempotencyKey was already used for a different apply; send a new idempotencyKey for a new apply.",
        IdempotentRequestInFlightException.ErrorKind or PlanApplyInProgressException.ErrorKind => $"Wait {SquidErrorResponses.RetryAfterSeconds(exception) ?? 1}s, then call again with the same arguments.",
        PlanIssueCodes.UnknownOperation => "Find the operation id with squid_search_operations, then call again.",
        PlanIssueCodes.OperationNotPlannable => "This operation cannot be called by an agent; find another with squid_search_operations.",
        PlanIssueCodes.MissingRouteValue or PlanIssueCodes.InvalidBody => "Fix the arguments (squid_describe_operation shows them), then call again.",
        _ => null
    };

    private static string ForStatus(SquidResponse envelope) => envelope.Code switch
    {
        HttpStatusCode.Forbidden when envelope.MissingPermission != null => $"Your key lacks the {envelope.MissingPermission} permission (roles that grant it: {string.Join(", ", envelope.SuggestedRoles ?? [])}); tell the user, and do not retry.",
        HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized => "You are not allowed to do this; tell the user, and do not retry.",
        HttpStatusCode.BadRequest or HttpStatusCode.UnprocessableEntity => envelope.FieldErrors is { Count: > 0 } errors ? $"Fix {string.Join(", ", errors.Select(e => e.Field))}, then call again." : "Fix the arguments, then call again.",
        HttpStatusCode.NotFound => "Check the id with a list or search tool, then call again.",
        HttpStatusCode.Conflict => "The state changed under you; read it again before you retry.",
        _ => "Squid failed on the server; do not retry blindly, tell the user."
    };
}
