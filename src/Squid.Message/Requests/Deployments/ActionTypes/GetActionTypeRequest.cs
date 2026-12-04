using Squid.Message.Attributes;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ActionTypes;

/// <summary>
/// The full spec of the action type <see cref="Type"/> (compared ignoring case): its properties and a minimal example. No data for an unknown or
/// Reserved type. Any signed-in caller, in no particular space.
/// </summary>
[MessageSummary("Describe a step type: its properties, which are required, and an example.")]
public class GetActionTypeRequest : IRequest
{
    public string Type { get; set; }
}

public class GetActionTypeResponse : SquidResponse<ActionTypeSpec>
{
}
