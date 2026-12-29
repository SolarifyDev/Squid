namespace Squid.Message.Models.Assistant;

/// <summary>One tool call the in-product assistant makes for a person: which user and space it acts in (always the server's own record, never what the model wrote in the arguments), which tool, and the arguments the model gave as a JSON object. <see cref="RunId"/> is the assistant run making the call, when one is: the approvals the call asks for record it.</summary>
public sealed record AssistantToolCall(int UserId, int SpaceId, string ToolName, string ArgumentsJson)
{
    public Guid? RunId { get; init; }

    /// <summary>The call comes from a harness over HTTP (see <c>IAssistantRunFeature.HttpBound</c>): a wait inside a tool is capped like any other MCP client's.</summary>
    public bool HttpBound { get; init; }

    /// <summary>Hears how a long call is going while it runs; null when nobody asked.</summary>
    public Func<string, CancellationToken, Task> OnProgress { get; init; }
}
