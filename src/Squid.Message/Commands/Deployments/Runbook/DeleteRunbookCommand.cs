using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookEdit)]
[MessageSummary("Delete a Runbook from a project.")]
[ChangeRisk(ChangeRisk.High)]
public class DeleteRunbookCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.Runbook)]
    public int Id { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId;
}

public class DeleteRunbookResponse : SquidResponse<DeleteRunbookResponseData>
{
}

public class DeleteRunbookResponseData
{
    public int Id { get; set; }
}
