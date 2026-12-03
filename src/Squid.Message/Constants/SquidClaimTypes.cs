namespace Squid.Message.Constants;

/// <summary>Claim types Squid issues itself. They are read back from authenticated principals, so the names are a contract: never rename them.</summary>
public static class SquidClaimTypes
{
    /// <summary>The id of the API key that authenticated the request; only on identities of the <see cref="AuthenticationSchemeConstants.ApiKeyAuthenticationScheme"/> scheme.</summary>
    public const string ApiKeyId = "squid:api_key_id";

    /// <summary>The kind of the API key that authenticated the request (the name of an <c>ApiKeyKind</c> member); only on identities of the <see cref="AuthenticationSchemeConstants.ApiKeyAuthenticationScheme"/> scheme.</summary>
    public const string ApiKeyKind = "squid:api_key_kind";
}
