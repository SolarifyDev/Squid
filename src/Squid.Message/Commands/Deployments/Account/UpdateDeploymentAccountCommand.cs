using System.Text.Json.Serialization;
using System.Text.Json;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Account;

[RequiresPermission(Permission.AccountEdit)]
[SeeAlso(ResourceTypeHints.DescribeAccounts)]
[MessageSummary("Update a deployment account and its credentials.")]
[ChangeRisk(ChangeRisk.High)]
public class UpdateDeploymentAccountCommand : ICommand, ISpaceScoped
{
    [ResourceScope(ResourceKind.DeploymentAccount)]
    public int Id { get; set; }
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public string Name { get; set; }
    [ResourceTypeDiscriminator(ResourceTypeKinds.Accounts, Edit = true)] public AccountType AccountType { get; set; }
    [SecretField, ShapedByResourceType] public JsonElement? Credentials { get; set; }
    [ResourceScopeExempt("the environments the account or certificate may be used in; it is managed at space level")]
    public List<int> EnvironmentIds { get; set; }

    /// <summary>
    /// Secret credential fields to empty (for example <c>["privateKeyPassphrase"]</c>). A secret left out of
    /// <see cref="Credentials"/>, or sent as null or "", keeps its stored value, so clearing one must be asked for here.
    /// </summary>
    public List<string> ClearCredentialFields { get; set; }
}

public class UpdateDeploymentAccountResponse : SquidResponse<UpdateDeploymentAccountResponseData>, IHasWarnings
{
    /// <summary>What the request does not match in its type's catalog entry (an unknown type or field, a missing required one). Null when nothing; an AI agent's request is refused instead.</summary>
    [JsonPropertyName("warnings")]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}

public class UpdateDeploymentAccountResponseData
{
    public DeploymentAccountDto DeploymentAccount { get; set; }
}
