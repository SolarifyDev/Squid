using Squid.Message.Enums.AiAgents;

namespace Squid.Api.AiAgents;

/// <summary>
/// Endpoint metadata of an entry that only AI agents use (the MCP endpoint): <see cref="AiAgentEntryExtension.UseAiAgentEntry"/> turns it into the
/// request's <c>IAiAgentEntryFeature</c>, so every call through the endpoint has <see cref="Origin"/>, whatever key or JWT it carries.
/// </summary>
public sealed record AiAgentEntryMetadata(CallerOrigin Origin);
