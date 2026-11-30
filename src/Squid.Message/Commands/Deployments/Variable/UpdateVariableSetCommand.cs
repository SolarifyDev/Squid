using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Variable;

[RequiresPermission(Permission.VariableEdit)]
public class UpdateVariableSetCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.VariableSet)]
    public int Id { get; set; }

    public string Name { get; set; }

    public string Description { get; set; }

    public int OwnerId { get; set; }

    public VariableSetOwnerType OwnerType { get; set; }

    /// <summary>The owning project when the set belongs to a project; the scope the authorization pipeline checks.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Project)]
    public int? OwnerProjectId => OwnerType == VariableSetOwnerType.Project ? OwnerId : null;

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    public List<VariableModel> Variables { get; set; } = new List<VariableModel>();

    /// <summary>The set's version the posted variables were read at; when given, a save over a newer version is refused (409).</summary>
    public int? Version { get; set; }
}

public class UpdateVariableSetResponse : SquidResponse<UpdateVariableSetResponseData>
{
}

public class UpdateVariableSetResponseData
{
    public VariableSetDto VariableSet { get; set; }
}
