namespace Squid.Message.Enums.Account;

/// <summary>Who an API key is for. Stored as <c>smallint</c> in <c>user_account_api_key.kind</c>; the values are persisted, never renumber.</summary>
public enum ApiKeyKind : short
{
    /// <summary>A key a person created for themselves. Only its hash is stored.</summary>
    User = 1,

    /// <summary>The shared install key of the internal user that generated install scripts embed, so its raw value stays readable.</summary>
    Bootstrap = 2
}
