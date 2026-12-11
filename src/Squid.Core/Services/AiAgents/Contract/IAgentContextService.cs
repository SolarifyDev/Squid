using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents.Contract;

/// <summary>What an AI agent works with: the contract and server it talks to, who it calls as, and the spaces it can use with their agent policies.</summary>
public interface IAgentContextService : IScopedDependency
{
    Task<AgentContextDto> GetAsync(CancellationToken ct);
}
