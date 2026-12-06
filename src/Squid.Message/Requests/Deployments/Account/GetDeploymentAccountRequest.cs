using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Response;

namespace Squid.Message.Requests.Deployments.Account;

/// <summary>One account of the request space, its credentials summarised; an account of another space, or none, is not found.</summary>
[RequiresPermission(Permission.AccountView)]
[MessageSummary("Get a deployment account of the current space.")]
public class GetDeploymentAccountRequest : IRequest, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.DeploymentAccount)]
    public int Id { get; set; }
}

public class GetDeploymentAccountResponse : SquidResponse<DeploymentAccountDto>
{
}
