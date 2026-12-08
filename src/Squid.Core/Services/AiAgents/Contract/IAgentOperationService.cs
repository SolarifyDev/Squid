using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;
using Squid.Message.Response;

namespace Squid.Core.Services.AiAgents.Contract;

/// <summary>The canonical operations an AI agent can call, searched for the caller, and how to call one.</summary>
public interface IAgentOperationService : IScopedDependency
{
    Task<PagedResult<AgentOperationDto>> SearchAsync(SearchOperationsRequest request, CancellationToken ct);

    /// <summary>Null when no operation an agent can name has <paramref name="operationId"/>.</summary>
    AgentOperationDescriptionDto Describe(string operationId);
}
