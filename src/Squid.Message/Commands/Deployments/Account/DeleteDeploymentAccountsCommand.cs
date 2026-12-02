using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Account;

[RequiresPermission(Permission.AccountDelete)]
public class DeleteDeploymentAccountsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [FromRouteValue("id")]
    [ResourceScope(ResourceKind.DeploymentAccount)]
    public List<int> Ids { get; set; }
}

public class DeleteDeploymentAccountsResponse : SquidResponse<DeleteDeploymentAccountsResponseData>
{
}

public class DeleteDeploymentAccountsResponseData : IReportsFailedIds
{
    public List<int> FailIds { get; set; }
}
