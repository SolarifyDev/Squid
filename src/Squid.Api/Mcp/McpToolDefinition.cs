using System.Text.Json.Nodes;
using Squid.Core.Services.AiAgents;
using Squid.Core.Settings.Mcp;
using Squid.Message.Enums.AiAgents;

namespace Squid.Api.Mcp;

/// <summary>
/// One row of the MCP tool table. A tool sends <see cref="MessageType"/>, bound from its arguments by the canonical operation that binds that
/// message (its input schema is that operation's own), or, when <see cref="MessageType"/> is null, the canonical operation the call names
/// (<c>squid_call_read</c>). <see cref="Kind"/> is the only kind of call the tool may send: the message's own kind, or a read for a tool that
/// names its operation. <see cref="Defaults"/> fills arguments the call leaves out.
/// </summary>
public sealed record McpToolDefinition(string Name, string Title, string Usage, Type MessageType, Func<McpSetting, JsonObject> Defaults = null)
{
    public AgentCallKind Kind => MessageType == null ? AgentCallKind.Read : AgentRiskPolicy.KindWhenSent(MessageType);

    /// <summary>Whether the call names the operation it sends, rather than the tool sending one message.</summary>
    public bool NamesOperation => MessageType == null;

    public static McpToolDefinition Sends<TMessage>(string name, string title, string usage, Func<McpSetting, JsonObject> defaults = null) => new(name, title, usage, typeof(TMessage), defaults);

    public static McpToolDefinition NamedRead(string name, string title, string usage) => new(name, title, usage, null);
}
