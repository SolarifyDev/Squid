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

    // Preserve the legacy nested value when it is supplied. Otherwise the middleware can inject the header.
    public int? SpaceId
    {
        get => Runbook?.SpaceId is int nested and not 0 ? nested : _spaceId;
        set => _spaceId = value;
    }
}

public class CreateRunbookResponse : SquidResponse<RunbookDto>
{
}
