using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Account;

[RequiresPermission(Permission.AccountDelete)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
public class DeleteDeploymentAccountsCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    public List<int> Ids { get; set; }
}

public class DeleteDeploymentAccountsResponse : SquidResponse<DeleteDeploymentAccountsResponseData>
{
}

public class DeleteDeploymentAccountsResponseData
{
    public List<int> FailIds { get; set; }
}
