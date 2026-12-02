using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Message.Requests.Deployments.Variable;

[RequiresPermission(Permission.VariableView)]
[MessageSummary("List the variable sets of the current space.")]
public class GetVariableSetsRequest : IPaginatedRequest, ISpaceScoped
{
    public int PageIndex { get; set; } = 1;

    public int PageSize { get; set; } = 20;

    public VariableSetOwnerType? OwnerType { get; set; }

    public int? OwnerId { get; set; }

    /// <summary>The owning project when the listing is for a project's sets; the scope the authorization pipeline checks.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Project)]
    public int? OwnerProjectId => OwnerType == VariableSetOwnerType.Project ? OwnerId : null;

    public int? SpaceId { get; set; }

    public string Keyword { get; set; }
}

public class GetVariableSetsResponse : SquidResponse<GetVariableSetsResponseData>
{
}

public class GetVariableSetsResponseData
{
    public int Count { get; set; }

    public List<VariableSetDto> VariableSets { get; set; } = new List<VariableSetDto>();
}
