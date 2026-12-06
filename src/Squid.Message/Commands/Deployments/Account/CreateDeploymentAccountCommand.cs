using System.Text.Json;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Account;

[RequiresPermission(Permission.AccountCreate)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
[MessageSummary("Create a deployment account with its credentials in the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateDeploymentAccountCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public string Name { get; set; }
    public AccountType AccountType { get; set; }
    [SecretField] public JsonElement? Credentials { get; set; }
    [ResourceScopeExempt("the environments the account or certificate may be used in; it is managed at space level")]
    public List<int> EnvironmentIds { get; set; }
}

public class CreateDeploymentAccountResponse : SquidResponse<CreateDeploymentAccountResponseData>
{
}

public class CreateDeploymentAccountResponseData
{
    public DeploymentAccountDto DeploymentAccount { get; set; }
}
