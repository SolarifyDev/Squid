using System.Text.Json;
using ModelContextProtocol.Protocol;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Assistant.Runs;
using Squid.Api.Mcp;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runners;

/// <summary>
/// The Squid tools a harness on a person's own computer calls through <c>/mcp</c> with its run token. It is the same code as the built-in assistant's tool call (<see cref="IAssistantToolExecutor"/>), so the allowlist, the fixed space, the caller origin
/// (<c>Assistant</c>), the write policy and the protected environments cannot drift apart: the arguments' <c>spaceId</c> is replaced, a <c>confirmedPlanId</c> counts for nothing and no question is ever sent to the harness. The server writes <c>tool.started</c> and
/// <c>tool.finished</c> itself and keeps what each call answered, so the turn can be stored as messages exactly as a built-in turn is. An apply that needs a person's approval is remembered for the run; once one waits, no further apply of the attempt runs.
/// </summary>
public sealed class AssistantRunToolCalls(IAssistantLocalRunStore localRuns, IAssistantToolExecutor tools, IPlanApprovals approvals, McpToolCatalog catalog)
{
    public const string ApplyAlreadyWaitingText = "Not run: an earlier apply in this turn is already waiting for the person's approval. Finish your answer; once they decide, you will be told how it went.";

    public const string RunNoLongerHeldText = "This run is no longer working: it was taken over, ended or cancelled. Stop.";

    public const string ToolNotAvailableText = "Not available: the assistant may only use the tools it was given.";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>The tools the assistant may run: of those listed, only what the allowlist allows (the read-only tools and the apply of a plan).</summary>
    public IList<Tool> AllowedOf(IEnumerable<Tool> listed) => listed.Where(t => catalog.Find(t.Name) is { } known && AssistantToolAllowlist.Allows(known.Definition)).ToList();

    public async Task<CallToolResult> CallAsync(AssistantRunIdentity run, string toolName, IDictionary<string, JsonElement> arguments, Func<string, CancellationToken, Task> onProgress, CancellationToken ct)
    {
        var call = new ModelToolCall($"call_{Guid.NewGuid():N}", toolName ?? string.Empty, arguments == null ? "{}" : JsonSerializer.Serialize(arguments, Json));
        var begun = await localRuns.BeginToolCallAsync(run.RunId, run.Attempt, call.Id, call.Name, call.ArgumentsJson, new RunEvent(AssistantEventKinds.ToolStarted, AssistantToolEvents.Started(call).ToJsonString()), ct).ConfigureAwait(false);

        if (!begun.Held) return ToCallToolResult(new AssistantToolResult(RunNoLongerHeldText, true, null));

        var result = begun.AlreadyAwaiting && call.Name == McpTools.ApplyPlan ? new AssistantToolResult(ApplyAlreadyWaitingText, true, null) : await ExecuteAsync(run, call, onProgress, ct).ConfigureAwait(false);
        var waitingPlanId = await WaitedPlanIdAsync(run, call, result, ct).ConfigureAwait(false);

        return await FinishAsync(run, call, result, waitingPlanId, ct).ConfigureAwait(false);
    }

    // A tool the harness named wrongly, or with arguments that do not parse, is an error it is told about and can correct; a tool it may not run, or a user the server may not act as, is refused with one fixed sentence.
    private async Task<AssistantToolResult> ExecuteAsync(AssistantRunIdentity run, ModelToolCall call, Func<string, CancellationToken, Task> onProgress, CancellationToken ct)
    {
        try
        {
            return await tools.ExecuteAsync(new AssistantToolCall(run.UserId, run.SpaceId, call.Name, call.ArgumentsJson) { RunId = run.RunId, HttpBound = true, OnProgress = onProgress }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AssistantToolUnknownException or AssistantToolArgumentsInvalidException)
        {
            return new AssistantToolResult(ex.Message, true, null);
        }
        catch (Exception ex) when (ex is AssistantToolNotAllowedException or AssistantSpaceIdInvalidException or AssistantUserDisabledException or AssistantUserNotAPersonException or AssistantUserNotFoundException or AssistantUserIdInvalidException)
        {
            return new AssistantToolResult(ToolNotAvailableText, true, null);
        }
    }

    // An apply the server refused for want of a person's approval, which this very run asked for and which still waits, is what the run waits for.
    private async Task<string> WaitedPlanIdAsync(AssistantRunIdentity run, ModelToolCall call, AssistantToolResult result, CancellationToken ct)
    {
        var planId = AssistantApprovalWait.RefusedPlanId(call.Name, result);

        if (planId == null) return null;

        var approval = await approvals.GetAsync(planId, run.UserId, ct).ConfigureAwait(false);

        return AssistantApprovalWait.IsWaitedOnBy(approval, run.RunId) ? planId : null;
    }

    private async Task<CallToolResult> FinishAsync(AssistantRunIdentity run, ModelToolCall call, AssistantToolResult result, string waitingPlanId, CancellationToken ct)
    {
        var text = AssistantToolResultLimits.Cap(result.Text);
        var finished = new RunEvent(AssistantEventKinds.ToolFinished, JsonSerializer.Serialize(new { id = call.Id, name = call.Name, isError = result.IsError, preview = AssistantToolResultLimits.Preview(text) }));

        if (!await localRuns.FinishToolCallAsync(run.RunId, run.Attempt, call.Id, text, result.IsError, waitingPlanId, finished, ct).ConfigureAwait(false)) return ToCallToolResult(new AssistantToolResult(RunNoLongerHeldText, true, null));

        return ToCallToolResult(result);
    }

    public static CallToolResult ToCallToolResult(AssistantToolResult result) => new()
    {
        Content = [new TextContentBlock { Text = result.Text ?? string.Empty }],
        StructuredContent = string.IsNullOrEmpty(result.StructuredJson) ? null : JsonDocument.Parse(result.StructuredJson).RootElement.Clone(),
        IsError = result.IsError
    };
}
