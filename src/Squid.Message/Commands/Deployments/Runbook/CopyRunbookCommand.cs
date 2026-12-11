using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookEdit)]
[MessageSummary("Copy a Runbook to a project.")]
[ChangeRisk(ChangeRisk.Medium)]
public class CopyRunbookCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.Runbook)]
    public int SourceRunbookId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }

    public string Name { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId;
}

public class CopyRunbookResponse : SquidResponse<RunbookDto>
{
}
