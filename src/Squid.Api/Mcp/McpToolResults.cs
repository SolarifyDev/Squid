using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Squid.Api.Errors;
using Squid.Api.Routing;
using Squid.Message.Response;

namespace Squid.Api.Mcp;

/// <summary>
/// A tool's answer. Success: the response's data as <c>{ "data": … }</c> structured content, repeated as JSON text; a result longer than
/// <c>MaxResultChars</c> is cut there in the text and marked <c>truncated</c>. Failure: an <c>isError</c> result whose structured content is the
/// REST error envelope (<see cref="SquidErrorResponses.From"/>) plus <c>nextStep</c>, so REST and MCP cannot tell an agent different things.
/// A success without data (nothing has the id) answers as a 404, as the canonical route does. Enums are names (<see cref="McpJson"/>), except
/// the envelope's <c>code</c>, which is the HTTP status number exactly as REST writes it.
/// </summary>
public static class McpToolResults
{
    public const string NextStepProperty = "nextStep";

    public const string TruncatedProperty = "truncated";

    public const string DataProperty = "data";

    public const string NotFoundErrorKind = "NotFound";

    public const string CodeProperty = "code";

    public static CallToolResult Success(SquidResponse response, int maxResultChars)
    {
        if (!EnvelopeData.IsSuccess(response)) return Failure(response, null);

        if (EnvelopeData.Of(response) is not { } data) return Failure(new SquidResponse { Code = HttpStatusCode.NotFound, Msg = "Nothing has that id.", ErrorKind = NotFoundErrorKind }, null);

        var text = JsonSerializer.Serialize(data, McpJson.Options);

        return text.Length <= maxResultChars ? Whole(text) : Truncated(text, maxResultChars);
    }

    public static CallToolResult Error(Exception exception) => Failure(SquidErrorResponses.From(exception), exception);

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

    private static CallToolResult Failure(SquidResponse envelope, Exception exception)
    {
        var nextStep = McpNextSteps.For(envelope, exception);
        var structured = JsonSerializer.SerializeToNode(envelope, envelope.GetType(), McpJson.Options)!.AsObject();

        structured[CodeProperty] = (int)envelope.Code;
        structured[NextStepProperty] = nextStep;

        return new CallToolResult { Content = [new TextContentBlock { Text = $"{envelope.Msg}\nNext step: {nextStep}" }], StructuredContent = JsonSerializer.SerializeToElement(structured), IsError = true };
    }
}
