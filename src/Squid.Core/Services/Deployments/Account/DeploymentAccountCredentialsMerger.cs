using System.Reflection;
using System.Text.Json;
using FluentValidation;
using FluentValidation.Results;
using Squid.Message.Attributes;
using Squid.Core.Services.Security;
using Squid.Message.Enums;

namespace Squid.Core.Services.Deployments.Account;

/// <summary>
/// Works out the credentials an account edit leaves behind. Only what the edit sends changes: a field it leaves out keeps
/// its stored value, and a secret sent as null, "" or a mask Squid writes (<see cref="SecretMasks"/>, what a read or an AI agent's
/// answer shows) also keeps its stored value (an edit form never has the secret to send back). Emptying a secret takes an explicit entry in the clear list. Changing the account type starts from nothing,
/// so every required field of the new type has to be sent.
/// </summary>
public static class DeploymentAccountCredentialsMerger
{
    public static object Merge(AccountType storedType, string storedJson, AccountType newType, JsonElement? incoming, IReadOnlyCollection<string> clearFields)
    {
        var typeChanged = storedType != newType;
        var credentials = typeChanged ? Create(newType) : DeploymentAccountCredentialsConverter.Deserialize(storedType, storedJson) ?? Create(newType);

        if (credentials == null) return null;

        ApplyIncoming(credentials, incoming);
        ApplyClears(credentials, clearFields);

        if (typeChanged) EnsureRequiredFields(credentials, newType);

        return credentials;
    }

    private static object Create(AccountType accountType) => DeploymentAccountCredentialsConverter.Deserialize(accountType, "{}");

    private static void ApplyIncoming(object credentials, JsonElement? incoming)
    {
        if (incoming is not { ValueKind: JsonValueKind.Object } json) return;

        foreach (var sent in json.EnumerateObject())
        {
            var property = FindField(credentials.GetType(), sent.Name);

            if (property == null) continue;

            var value = CredentialFieldTrimming.Normalize(property, ReadString(sent.Value));

            if (IsSecret(property) && (string.IsNullOrEmpty(value) || SecretMasks.IsMask(value))) continue;

            property.SetValue(credentials, value);
        }
    }

    private static void ApplyClears(object credentials, IReadOnlyCollection<string> clearFields)
    {
        if (clearFields == null || clearFields.Count == 0) return;

        var unknown = clearFields.Where(name => FindField(credentials.GetType(), name) == null).ToList();

        if (unknown.Count > 0)
            throw new ValidationException(unknown.Select(name => new ValidationFailure("ClearCredentialFields", $"'{name}' is not a credential field of this account type")));

        foreach (var name in clearFields)
            FindField(credentials.GetType(), name).SetValue(credentials, null);
    }

    private static void EnsureRequiredFields(object credentials, AccountType newType)
    {
        var missing = Fields(credentials.GetType()).Where(p => p.IsDefined(typeof(RequiredFieldAttribute)) && string.IsNullOrEmpty((string)p.GetValue(credentials))).ToList();

        if (missing.Count == 0) return;

        throw new ValidationException(missing.Select(p => new ValidationFailure($"Credentials.{JsonNamingPolicy.CamelCase.ConvertName(p.Name)}", $"Changing the account type to {newType} needs a value for {p.Name}")));
    }

    private static string ReadString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => value.GetString(),
        _ => value.GetRawText()
    };

    private static PropertyInfo FindField(Type type, string name) => Fields(type).FirstOrDefault(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<PropertyInfo> Fields(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string) && p.CanWrite);

    private static bool IsSecret(PropertyInfo property) => property.IsDefined(typeof(SecretFieldAttribute));
}
