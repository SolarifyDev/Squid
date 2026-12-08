using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Message.Models.Plans;

/// <summary>
/// One existing resource an operation names (a <c>[ResourceScope]</c> id): where it is named (<see cref="Path"/> in the message), the space it
/// belongs to and the projects, project groups and environments it sits in. <see cref="Found"/> is false for an id that matches nothing.
/// </summary>
public class PlanTargetDto
{
    public ResourceKind Kind { get; set; }

    public int Id { get; set; }

    public string Path { get; set; }

    public bool Found { get; set; }

    public int? SpaceId { get; set; }

    public List<ResourceScopeTarget> Placements { get; set; } = [];
}
