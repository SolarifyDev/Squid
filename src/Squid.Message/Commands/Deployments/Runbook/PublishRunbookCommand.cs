using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookPublish)]
[MessageSummary("Publish a snapshot of a Runbook draft.")]
[ChangeRisk(ChangeRisk.Medium)]
public class PublishRunbookCommand : ICommand, ISpaceScoped
{
    [ResourceScopeExempt("The Runbook must belong to the scoped project and space; the handler verifies ownership.")]
    public int Id { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
    public int? SpaceId { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId;
}

public class PublishRunbookResponse : SquidResponse<RunbookPublishedSnapshotDto>
{
}
