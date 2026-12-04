using Squid.Message.Attributes;
using Squid.Message.Models.AiAgents;
using Squid.Message.Response;

namespace Squid.Message.Requests.AiAgents;

/// <summary>How to call the canonical operation <see cref="OperationId"/>: its inputs, answer, permissions and agent facts. No data when no operation an agent can name has the id.</summary>
[MessageSummary("Describe how to call an operation.")]
public class DescribeOperationRequest : IRequest
{
    public string OperationId { get; set; }
}

public class DescribeOperationResponse : SquidResponse<AgentOperationDescriptionDto>
{
}
