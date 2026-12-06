using System.Text.Json.Serialization;
using System.Text.Json;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Account;

[RequiresPermission(Permission.AccountCreate)]
[SpaceLevelResource("accounts and certificates are space-level infrastructure")]
[SeeAlso(ResourceTypeHints.DescribeAccounts)]
[MessageSummary("Create a deployment account with its credentials in the current space.")]
[ChangeRisk(ChangeRisk.High)]
public class CreateDeploymentAccountCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
    public string Name { get; set; }
    [ResourceTypeDiscriminator(ResourceTypeKinds.Accounts)] public AccountType AccountType { get; set; }
    [SecretField, ShapedByResourceType] public JsonElement? Credentials { get; set; }
    [ResourceScopeExempt("the environments the account or certificate may be used in; it is managed at space level")]
    public List<int> EnvironmentIds { get; set; }
}

public class CreateDeploymentAccountResponse : SquidResponse<CreateDeploymentAccountResponseData>, IHasWarnings
{
    /// <summary>What the request does not match in its type's catalog entry (an unknown type or field, a missing required one). Null when nothing; an AI agent's request is refused instead.</summary>
    [JsonPropertyName("warnings")]
    [JsonPropertyOrder(1)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}

public class CreateDeploymentAccountResponseData
{
    public DeploymentAccountDto DeploymentAccount { get; set; }
}
