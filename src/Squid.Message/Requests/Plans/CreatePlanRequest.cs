using Squid.Message.Attributes;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.Message.Requests.Plans;

/// <summary>
/// Previews a batch of operations (a single operation is a one-item batch) without running any of them: each one goes through the whole
/// pipeline as the caller and stops right before its handler. Needs no permission of its own, since every operation is authorized as the caller.
/// </summary>
[MessageSummary("Preview a batch of operations without changing anything.")]
public class CreatePlanRequest : IRequest, ISpaceScoped
{
    public const int MaxOperations = 50;

    public int? SpaceId { get; set; }

    public List<PlanOperationDto> Operations { get; set; } = [];
}

public class CreatePlanResponse : SquidResponse<PlanDto>
{
}
