using Squid.Message.Models.AiAgents;

namespace Squid.Core.Services.AiAgents.Contract;

/// <summary>
/// The canonical operations an AI agent can name (the ones the operation binder binds from a request), with the same facts the canonical
/// OpenAPI document publishes for them. Implemented by the API, which owns the route table and the document, as <see cref="Plans.IOperationBinder"/> is.
/// </summary>
public interface IOperationCatalog
{
    IReadOnlyList<CatalogedOperation> Operations { get; }

    /// <summary>How to call the operation <paramref name="operationId"/>; null when no operation an agent can name has that id.</summary>
    AgentOperationDescriptionDto Describe(string operationId);
}
