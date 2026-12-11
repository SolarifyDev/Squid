using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Variable;

/// <summary>
/// One page of the request space's variable sets, optionally of one owner, narrowed to the caller's scope. A listed set carries no variables,
/// so no value (sensitive or not) is ever listed.
/// </summary>
[RequiresPermission(Permission.VariableView)]
[MessageSummary("List the variable sets of the current space.")]
public class ListVariableSetsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    public VariableSetOwnerType? OwnerType { get; set; }

    public int? OwnerId { get; set; }

    /// <summary>The owning project when the listing is for a project's sets; the scope the authorization pipeline checks.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Project)]
    public int? OwnerProjectId => OwnerType == VariableSetOwnerType.Project ? OwnerId : null;
}

public class ListVariableSetsResponse : SquidResponse<PagedResult<VariableSetDto>>
{
}
