using System.Text.Json;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Account;

[RequiresPermission(Permission.AccountEdit)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
public class UpdateDeploymentAccountCommand : ICommand, ISpaceScoped
{
    public int Id { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public string Name { get; set; }
    public AccountType AccountType { get; set; }
    public JsonElement? Credentials { get; set; }
    [ResourceScopeExempt("the environments the account or certificate may be used in; it is managed at space level")]
    public List<int> EnvironmentIds { get; set; }

    /// <summary>
    /// Secret credential fields to empty (for example <c>["privateKeyPassphrase"]</c>). A secret left out of
    /// <see cref="Credentials"/>, or sent as null or "", keeps its stored value, so clearing one must be asked for here.
    /// </summary>
    public List<string> ClearCredentialFields { get; set; }
}

public class UpdateDeploymentAccountResponse : SquidResponse<UpdateDeploymentAccountResponseData>
{
}

public class UpdateDeploymentAccountResponseData
{
    public DeploymentAccountDto DeploymentAccount { get; set; }
}
