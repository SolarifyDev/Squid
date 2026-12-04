using Squid.Message.Enums.AiAgents;

namespace Squid.Core.Services.AiAgents;

/// <summary>The entry feature an AI-agent-only entry sets on <c>HttpContext.Features</c>: every call through it has <see cref="Origin"/>.</summary>
public sealed record AiAgentEntryFeature(CallerOrigin Origin) : IAiAgentEntryFeature;
