using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Deployments.Account;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.ResourceTypes;

namespace Squid.Core.Services.ResourceTypes.Catalogs;

/// <summary>
/// The account types: every <see cref="AccountType"/> the credentials converter reads credentials for, each field from its credentials class (its
/// JSON name as stored, <c>[RequiredField]</c>, <c>[SecretField]</c> and <c>[FieldHelp]</c>). Nothing is declared here: a new account type is a
/// new credentials class in the converter's map. <see cref="WithoutCredentials"/> are the enum values that have none, so no account is made of them.
/// </summary>
public sealed class AccountTypeCatalog : IResourceTypeCatalog
{
    public const string CredentialsLocation = "credentials";

    /// <summary>Account types the server reads no credentials for: <c>None</c> (no type) and the legacy management-certificate Azure subscription.</summary>
    public static readonly IReadOnlySet<AccountType> WithoutCredentials = new HashSet<AccountType> { AccountType.None, AccountType.AzureSubscription };

    private readonly Lazy<IReadOnlyList<ResourceTypeDto>> _types = new(Describe);

    public string Kind => ResourceTypeKinds.Accounts;

    public string Summary => "Deployment account types: the credentials each one takes (in credentials) and which of them are secret.";

    public string Discriminator => "accountType";

    public IReadOnlyList<ResourceTypeDto> Types => _types.Value;

    private static IReadOnlyList<ResourceTypeDto> Describe() => Enum.GetValues<AccountType>().Where(t => !WithoutCredentials.Contains(t)).Select(t => DescribeType(t, DeploymentAccountCredentialsConverter.GetCredentialsType(t))).ToList();

    private static ResourceTypeDto DescribeType(AccountType accountType, Type credentials)
    {
        var name = accountType.ToString();
        var value = JsonValue.Create((int)accountType);
        var fields = credentials.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => DescribeField(name, p)).ToList();

        return new ResourceTypeDto { Type = name, Value = value, Summary = credentials.GetCustomAttribute<FieldHelpAttribute>()?.Help, Fields = fields, Example = ResourceTypeCatalogs.Example("accountType", value, fields) };
    }

    private static ResourceFieldSpec DescribeField(string accountType, PropertyInfo property)
    {
        var help = property.GetCustomAttribute<FieldHelpAttribute>();
        var secret = property.IsDefined(typeof(SecretFieldAttribute));

        return new ResourceFieldSpec
        {
            Name = JsonNamingPolicy.CamelCase.ConvertName(property.Name),
            In = CredentialsLocation,
            Type = ResourceTypeCatalogs.StringType,
            Required = property.IsDefined(typeof(RequiredFieldAttribute)),
            Secret = secret,
            Help = help?.Help,
            Example = secret ? ResourceTypeCatalogs.SecretMarker($"{accountType}: {help?.Help?.TrimEnd('.')}") : help?.Example is { } example ? JsonValue.Create(example) : null
        };
    }
}
