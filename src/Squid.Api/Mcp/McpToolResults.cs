using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using System.Text.Json.Serialization;
using Squid.Api.Errors;
using Squid.Api.Mcp.Exceptions;
using Squid.Api.Routing;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// A tool's answer. Success: the response's data as <c>{ "data": … }</c> structured content, repeated as JSON text; a result longer than
/// <c>MaxResultChars</c> is cut there in the text and marked <c>truncated</c>. Failure: an <c>isError</c> result whose structured content is the
/// REST error envelope (<see cref="SquidErrorResponses.From"/>) plus <c>nextStep</c>, so REST and MCP cannot tell an agent different things.
/// A success without data (nothing has the id) answers as a 404, as the canonical route does. Enums are names (<see cref="McpJson"/>), except
/// the envelope's <c>code</c>, which is the HTTP status number exactly as REST writes it. A plan preview also says how to apply it; a plan
/// waiting for confirmation shows its summary in the text.
/// </summary>
public static class McpToolResults
{
    public const string NextStepProperty = "nextStep";

    public const string TruncatedProperty = "truncated";

    public const string DataProperty = "data";

    public const string NotFoundErrorKind = "NotFound";

    public const string CodeProperty = "code";

    public const string ApplyWithProperty = "applyWith";

    public const string NotAppliedStatus = "NotApplied";

    /// <summary>Why a plan was not applied when the person did not confirm it (their answer, decline, cancel or a form left at no, is in <c>answer</c>).</summary>
    public const string DeclinedReason = "declined";

    private static readonly JsonSerializerOptions OperationOptions = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    public static CallToolResult Success(SquidResponse response, int maxResultChars)
    {
        if (!EnvelopeData.IsSuccess(response)) return Failure(response, null);

        if (EnvelopeData.Of(response) is not { } data) return Failure(new SquidResponse { Code = HttpStatusCode.NotFound, Msg = "Nothing has that id.", ErrorKind = NotFoundErrorKind }, null);

        var text = JsonSerializer.Serialize(data, McpJson.Options);

        return text.Length <= maxResultChars ? Whole(text) : Truncated(text, maxResultChars);
    }

    /// <summary>A read: its data as <see cref="Success"/>, plus <c>nextStep</c> when the data runs on (<see cref="McpNextSteps.ForRead"/>) and was not cut.</summary>
    public static CallToolResult Read(SquidResponse response, int maxResultChars)
    {
        var result = Success(response, maxResultChars);

        if (result.IsError == true || IsTruncated(result) || McpNextSteps.ForRead(EnvelopeData.Of(response)) is not { } nextStep) return result;

        return WithNextStep(result, nextStep);
    }

    private static bool IsTruncated(CallToolResult result) => result.StructuredContent!.Value.TryGetProperty(TruncatedProperty, out var truncated) && truncated.GetBoolean();

    public static CallToolResult Error(Exception exception, string nextStep = null) => Failure(SquidErrorResponses.From(exception), exception, nextStep);

    /// <summary>The result of applying a plan: its data as <see cref="Success"/>, plus <c>nextStep</c> (what to follow, or how to resume one that did not apply in full).</summary>
    public static CallToolResult Applied(SquidResponse response, int maxResultChars)
    {
        var result = Success(response, maxResultChars);

        if (result.IsError == true || EnvelopeData.Of(response) is not ApplyPlanResultDto applied) return result;

        return WithNextStep(result, McpNextSteps.ForApplied(applied));
    }

    /// <summary>
    /// A plan preview: its data as <see cref="Success"/>, plus <c>nextStep</c> and, when a token was issued, <c>applyWith</c>: the arguments of
    /// <c>squid_apply_plan</c> exactly as the preview was sent (the token binds that very request), so the agent never rebuilds them.
    /// </summary>
    public static CallToolResult Preview(SquidResponse response, CreatePlanRequest request, int maxResultChars)
    {
        var result = Success(response, maxResultChars);

        if (result.IsError == true || EnvelopeData.Of(response) is not PlanDto plan) return result;

        var applyWith = plan.Token == null ? null : ApplyArguments(plan, request);

        return WithNextStep(result, McpNextSteps.ForPlan(plan), applyWith);
    }

    private static CallToolResult WithNextStep(CallToolResult result, string nextStep, JsonObject applyWith = null)
    {
        var structured = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!.AsObject();

        structured[NextStepProperty] = nextStep;

        if (applyWith != null) structured[ApplyWithProperty] = applyWith;

        return new CallToolResult { Content = [.. result.Content, new TextContentBlock { Text = applyWith == null ? $"Next step: {nextStep}" : $"Next step: {nextStep}\n{ApplyWithProperty}: {applyWith.ToJsonString()}" }], StructuredContent = JsonSerializer.SerializeToElement(structured), IsError = false };
    }

    /// <summary>A plan the person did not confirm: not a failure, nothing ran and the token is unused.</summary>
    public static CallToolResult NotApplied(PlanNotConfirmedException exception)
    {
        var nextStep = "The user did not confirm the plan, so nothing ran. Do not apply it unless they ask you to again.";
        var structured = new JsonObject { [DataProperty] = new JsonObject { ["planId"] = exception.PlanId, ["status"] = NotAppliedStatus, ["reason"] = DeclinedReason, ["answer"] = exception.Reason }, [NextStepProperty] = nextStep };

        return new CallToolResult { Content = [new TextContentBlock { Text = $"Plan {exception.PlanId} was not applied ({exception.Reason}).\nNext step: {nextStep}" }], StructuredContent = JsonSerializer.SerializeToElement(structured), IsError = false };
    }

    private static JsonObject ApplyArguments(PlanDto plan, CreatePlanRequest request) => new()
    {
        ["token"] = plan.Token,
        ["operations"] = JsonSerializer.SerializeToNode(request.Operations, OperationOptions),
        [McpToolCatalog.SpaceIdArgument] = request.SpaceId
    };

    private static CallToolResult Whole(string text) => new()
    {
        Content = [new TextContentBlock { Text = text }],
        StructuredContent = JsonSerializer.SerializeToElement(new JsonObject { [DataProperty] = JsonNode.Parse(text), [TruncatedProperty] = false }),
        IsError = false
    };

    private static CallToolResult Truncated(string text, int maxResultChars)
    {
        var nextStep = $"The result has {text.Length} characters and only the first {maxResultChars} are shown; narrow the call (take/skip or a filter) to read the rest.";

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = text[..CutAt(text, maxResultChars)] }, new TextContentBlock { Text = nextStep }],
            StructuredContent = JsonSerializer.SerializeToElement(new JsonObject { [TruncatedProperty] = true, ["totalChars"] = text.Length, [NextStepProperty] = nextStep }),
            IsError = false
        };
    }

    /// <summary>Where to cut <paramref name="text"/> to at most <paramref name="maxResultChars"/> characters: never between the two halves of a surrogate pair, so the cut text is still valid UTF-16.</summary>
    public static int CutAt(string text, int maxResultChars) => char.IsHighSurrogate(text[maxResultChars - 1]) ? maxResultChars - 1 : maxResultChars;

    private static CallToolResult Failure(SquidResponse envelope, Exception exception, string nextStepOverride = null)
    {
        var nextStep = nextStepOverride ?? McpNextSteps.For(envelope, exception);
        var structured = JsonSerializer.SerializeToNode(envelope, envelope.GetType(), McpJson.Options)!.AsObject();

        structured[CodeProperty] = (int)envelope.Code;
        structured[NextStepProperty] = nextStep;

        return new CallToolResult { Content = [new TextContentBlock { Text = $"{envelope.Msg}\n{DetailOf(exception)}Next step: {nextStep}" }], StructuredContent = JsonSerializer.SerializeToElement(structured), IsError = true };
    }

    // A plan waiting for a person's confirmation shows what they confirm, as the agent must show it to them.
    private static string DetailOf(Exception exception) => exception is PlanConfirmationRequiredException confirmation ? $"\n{McpConfirmation.Summary(confirmation.Confirmation)}\n" : string.Empty;
}
