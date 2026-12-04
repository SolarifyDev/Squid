using Squid.Message.Attributes;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.ActionTypes;

/// <summary>
/// The action types a deployment step can run, one line each, narrowed by <see cref="Category"/> and <see cref="TargetKind"/> when set. Reserved
/// types (no handler) are left out. Any signed-in caller, in no particular space.
/// </summary>
[MessageSummary("List the step types a deployment step can run.")]
public class ListActionTypesRequest : IRequest
{
    public ActionTypeCategory? Category { get; set; }

    /// <summary>Only the types a target of this kind runs.</summary>
    public ActionTargetKind? TargetKind { get; set; }
}

public class ListActionTypesResponse : SquidResponse<List<ActionTypeSummaryDto>>
{
}
