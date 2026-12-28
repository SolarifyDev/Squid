using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookEdit)]
[MessageSummary("Create a Runbook in a project.")]
[ChangeRisk(ChangeRisk.Low)]
public class CreateRunbookCommand : ICommand, ISpaceScoped
{
    private int? _spaceId;

    public CreateRunbookModel Runbook { get; set; }

    [ResourceScope(ResourceKind.Project)]
    [System.Text.Json.Serialization.JsonIgnore]
    public int? ProjectId => Runbook?.ProjectId;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasExplicitSpaceId => _spaceId.HasValue;

    // Explicit top-level SpaceId (including middleware/controller header injection) takes precedence;
    // fall back to a positive legacy nested value when top-level SpaceId is omitted.
    public int? SpaceId
    {
        get => _spaceId ?? (Runbook?.SpaceId is > 0 ? Runbook.SpaceId : null);
        set => _spaceId = value;
    }
}

public class CreateRunbookResponse : SquidResponse<RunbookDto>
{
}
