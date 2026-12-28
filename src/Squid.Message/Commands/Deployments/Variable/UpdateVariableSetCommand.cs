using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Variable;

[RequiresPermission(Permission.VariableEdit)]
[MessageSummary("Update a variable set and its variables.")]
[ChangeRisk(ChangeRisk.Medium)]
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

    /// <summary>The owning environment when the set belongs to an environment; the scope the authorization pipeline checks.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Environment)]
    public int? OwnerEnvironmentId => OwnerType == VariableSetOwnerType.Environment ? OwnerId : null;

    /// <summary>The library variable set the set belongs to when it is a library set; it must be in the same space.</summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.LibraryVariableSet)]
    public int? OwnerLibraryVariableSetId => OwnerType == VariableSetOwnerType.LibraryVariableSet ? OwnerId : null;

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
