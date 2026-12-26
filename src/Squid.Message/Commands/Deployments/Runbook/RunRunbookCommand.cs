using System.Net;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Idempotency;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Runbook;

[RequiresPermission(Permission.RunbookRun)]
[MessageSummary("Start a published Runbook in an environment.")]
[ChangeRisk(ChangeRisk.High)]
public class RunRunbookCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.Runbook)]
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

public class RunRunbookResponse : SquidResponse<RunbookRunDto>, IRetryableIdempotentResponse
{
    // A dispatch failure must not mark the plan operation as completed.
    bool IRetryableIdempotentResponse.CanRetry => Code == HttpStatusCode.ServiceUnavailable;
}
