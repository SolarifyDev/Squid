using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using Squid.Core.Services.Plans;
using Squid.Message.Models.Plans;

namespace Squid.Api.Mcp;

/// <summary>
/// How the MCP endpoint has a person confirm a plan that requires it (High risk), in one of two ways, each recorded on the plan-applied event as
/// the confirmation method. <see cref="Elicitation"/>: the client declared MRTR and form elicitation, so the server asks it to show the summary
/// and one yes/no question (form elicitation never asks for a secret). <see cref="Resend"/>: the agent shows the summary itself and calls again
/// with <c>confirmedPlanId</c>. The summary is rendered here, by one function for both, from the server's own <see cref="PlanConfirmationDto"/>
/// (never from what the client describes); a secret field is only said to be set.
/// </summary>
public static class McpConfirmation
{
    public const string Elicitation = "elicitation";

    public const string Resend = "resend";

    /// <summary>The key of the one input the server asks for, and of the one boolean field of its form.</summary>
    public const string InputKey = "confirm";

    public static ElicitRequestParams Question(PlanConfirmationDto confirmation) => new()
    {
        Message = $"{Summary(confirmation)}\nApply this plan?",
        RequestedSchema = new ElicitRequestParams.RequestSchema
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition> { [InputKey] = new ElicitRequestParams.BooleanSchema { Title = "Apply this plan", Description = "Yes runs every operation above, in order.", Default = false } },
            Required = [InputKey]
        }
    };

    /// <summary>Why the answer brought back does not confirm the plan (<c>decline</c>, <c>cancel</c>, or <c>unconfirmed</c> for an accepted form left at no); null when it confirms it.</summary>
    public static string RefusalOf(IDictionary<string, InputResponse> responses)
    {
        if (responses == null || !responses.TryGetValue(InputKey, out var response)) return "cancel";

        var answer = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo);

        if (answer is not { IsAccepted: true }) return answer?.Action ?? "cancel";

        return answer.Content?.TryGetValue(InputKey, out var confirmed) == true && confirmed.ValueKind == JsonValueKind.True ? null : "unconfirmed";
    }

    public static string Summary(PlanConfirmationDto confirmation)
    {
        var text = new StringBuilder($"Plan {PersonText.Value(confirmation.PlanId)} ({confirmation.Risk} risk, expires {confirmation.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm:ss} UTC) will:\n");

        for (var index = 0; index < confirmation.Operations.Count; index++) AppendOperation(text, index + 1, confirmation.Operations[index]);

        return text.ToString();
    }

    // Every value is written through PersonText, so nothing in it (a project name, a role, a step property) can start a line of its own.
    private static void AppendOperation(StringBuilder text, int number, PlanOperationSummaryDto operation)
    {
        text.Append($"{number}. {PersonText.Line(operation.Summary)} ({PersonText.Value(operation.OperationId)}, {operation.Risk?.ToString() ?? "undeclared"} risk)\n");

        foreach (var detail in operation.Details) text.Append($"   - {PersonText.Detail(detail)}\n");

        foreach (var reason in operation.RiskReasons) text.Append($"   - touches protected environment {PersonText.Value(reason.EnvironmentName)} (#{reason.EnvironmentId})\n");

        foreach (var target in operation.Targets) text.Append($"   - names {target.Kind} #{target.Id}{(target.Found ? string.Empty : " (not found)")}\n");

        foreach (var change in operation.Diff?.Changes ?? []) text.Append($"   - {Change(change)}\n");
    }

    private static string Change(PlanFieldChangeDto change) => change.IsSecret ? $"{PersonText.Value(change.Path)}: set (secret, not shown)" : $"{PersonText.Value(change.Path)}: {Value(change.Current)} -> {Value(change.Requested)}";

    private static string Value(JsonElement? value) => value is { ValueKind: not JsonValueKind.Undefined } element ? PersonText.Value(element.GetRawText()) : "(none)";
}
