using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookRun)]
[MessageSummary("Start a published Runbook in an environment.")]
[ChangeRisk(ChangeRisk.High)]
public class RunRunbookCommand : ICommand, ISpaceScoped
{
    [ResourceScopeExempt("The Runbook must belong to the scoped project and space; the handler verifies ownership.")]
    public int Id { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Environment)]
    public int EnvironmentId { get; set; }

    public int? ExpectedSnapshotId { get; set; }

    public Guid? IdempotencyKey { get; set; }

    int? ISpaceScoped.SpaceId => SpaceId;
}

public class RunRunbookResponse : SquidResponse<RunbookRunDto>
{
}
