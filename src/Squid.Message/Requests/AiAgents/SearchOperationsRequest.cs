using Squid.Message.Attributes;
using Squid.Message.Models.AiAgents;
using Squid.Message.Response;

namespace Squid.Message.Requests.AiAgents;

/// <summary>
/// One page of the canonical operations an AI agent can send, best match of <see cref="Query"/> first (every operation when it is empty), of
/// <see cref="Kind"/> <c>read</c>, <c>change</c> or <c>any</c> (the default). Operations agents are never allowed, and ones needing a permission the
/// caller holds nowhere, are left out; the pipeline still decides each call.
/// </summary>
[MessageSummary("Search the operations an AI agent can call.")]
public class SearchOperationsRequest : PagedRequest, IRequest
{
    public const string AnyKind = "any";

    public string Query { get; set; }

    public string Kind { get; set; }
}

public class SearchOperationsResponse : SquidResponse<PagedResult<AgentOperationDto>>
{
}
