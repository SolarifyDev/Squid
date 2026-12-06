using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Account;

/// <summary>One page of the request space's accounts. Credentials are summarised (a secret is reported only as stored or not).</summary>
[RequiresPermission(Permission.AccountView)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
[MessageSummary("List the deployment accounts of the current space.")]
public class ListDeploymentAccountsRequest : PagedRequest, IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }
}

public class ListDeploymentAccountsResponse : SquidResponse<PagedResult<DeploymentAccountDto>>
{
}
