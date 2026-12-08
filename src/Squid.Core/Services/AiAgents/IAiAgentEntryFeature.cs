using Squid.Message.Enums.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// Set on <c>HttpContext.Features</c> by an entry that only AI agents use (the MCP endpoint, the assistant's tool executor). Every call through
/// such an entry is an AI-agent call, whatever key or JWT it carries.
/// </summary>
public interface IAiAgentEntryFeature
{
    CallerOrigin Origin { get; }
}
