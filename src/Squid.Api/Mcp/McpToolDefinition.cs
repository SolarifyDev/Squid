using System.Text.Json.Nodes;
using Squid.Core.Services.AiAgents;
using Squid.Core.Settings.Mcp;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Requests.Plans;

namespace Squid.Api.Mcp;

/// <summary>
/// One row of the MCP tool table. A tool sends <see cref="MessageType"/>, bound from its arguments by the canonical operation that binds that
/// message (its input schema is that operation's own), or, when <see cref="MessageType"/> is null, the canonical operation the call names
/// (<c>squid_call_read</c>). A tool with a <see cref="PlannedType"/> takes the arguments of the operation that binds that command and previews
/// it as a one-operation plan (<see cref="MessageType"/> is then the plan preview): it never sends the command itself. <see cref="Kind"/> is the
/// only kind of call the tool may send: the message's own kind, or a read for a tool that names its operation. <see cref="Defaults"/> fills
/// arguments the call leaves out.
/// </summary>
public sealed record McpToolDefinition(string Name, string Title, string Usage, Type MessageType, Func<McpSetting, JsonObject> Defaults = null, Type PlannedType = null, TimeSpan? AnswerLifetime = null)
{
    public AgentCallKind Kind => MessageType == null ? AgentCallKind.Read : AgentRiskPolicy.KindWhenSent(MessageType);

    /// <summary>Whether the call names the operation it sends, rather than the tool sending one message.</summary>
    public bool NamesOperation => MessageType == null;

    /// <summary>Whether the tool applies a plan: every apply carries an idempotency key, and only the server says how its plan was confirmed.</summary>
    public bool AppliesPlan => Kind == AgentCallKind.PlanApply;

    /// <summary>Whether the tool sends a direct change itself (only a Low one: see <see cref="McpToolAnnotations"/>), with an idempotency key.</summary>
    public bool SendsChange => Kind == AgentCallKind.Direct;

    /// <summary>Whether the call takes an <c>idempotencyKey</c>: the apply of a plan and a direct change always carry one.</summary>
    public bool TakesIdempotencyKey => AppliesPlan || SendsChange;

    /// <summary>Whether the message carries plan operations, read exactly as sent: a reference to an earlier operation's result stays a reference.</summary>
    public bool CarriesPlan => MessageType == typeof(CreatePlanRequest) || MessageType == typeof(ApplyPlanCommand);

    public static McpToolDefinition Sends<TMessage>(string name, string title, string usage, Func<McpSetting, JsonObject> defaults = null) => new(name, title, usage, typeof(TMessage), defaults);

    /// <summary>
    /// A tool that sends a Low-risk command directly: its answer is needed now (an upload URL), and a plan would not hand it back. An answer that
    /// lives only <paramref name="answerLifetime"/> is never replayed past it (<c>McpIdempotencyKeys.ForCall</c>).
    /// </summary>
    public static McpToolDefinition Changes<TCommand>(string name, string title, string usage, TimeSpan? answerLifetime = null) where TCommand : Mediator.Net.Contracts.ICommand => new(name, title, usage, typeof(TCommand), AnswerLifetime: answerLifetime);

    public static McpToolDefinition NamedRead(string name, string title, string usage) => new(name, title, usage, null);

    public static McpToolDefinition Plans<TCommand>(string name, string title, string usage) where TCommand : Mediator.Net.Contracts.ICommand => new(name, title, usage, typeof(CreatePlanRequest), PlannedType: typeof(TCommand));
}
