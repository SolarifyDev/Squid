using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Variable;

[RequiresPermission(Permission.VariableEdit)]
[MessageSummary("Create a variable set for a project or a library.")]
[ChangeRisk(ChangeRisk.Medium)]
public class CreateVariableSetCommand : ICommand, ISpaceScoped
{
    public string Name { get; set; }

    public string Description { get; set; }

    public int OwnerId { get; set; }

    public VariableSetOwnerType OwnerType { get; set; }

    /// <summary>The owning project when the set belongs to a project; the scope the authorization pipeline checks.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Project)]
    public int? OwnerProjectId => OwnerType == VariableSetOwnerType.Project ? OwnerId : null;

    /// <summary>The owning environment when the set belongs to an environment; the scope the authorization pipeline checks.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Environment)]
    public int? OwnerEnvironmentId => OwnerType == VariableSetOwnerType.Environment ? OwnerId : null;

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    public List<VariableModel> Variables { get; set; } = new List<VariableModel>();
}

public class CreateVariableSetResponse : SquidResponse<CreateVariableSetResponseData>
{
}

public class CreateVariableSetResponseData
{
    public VariableSetDto VariableSet { get; set; }
}
