namespace Squid.Message.Constants;

/// <summary>Claim types Squid issues itself. They are read back from authenticated principals, so the names are a contract: never rename them.</summary>
public static class SquidClaimTypes
{
    /// <summary>The id of the API key that authenticated the request; only on identities of the <see cref="AuthenticationSchemeConstants.ApiKeyAuthenticationScheme"/> scheme.</summary>
    public const string ApiKeyId = "squid:api_key_id";

    /// <summary>The kind of the API key that authenticated the request (the name of an <c>ApiKeyKind</c> member); only on identities of the <see cref="AuthenticationSchemeConstants.ApiKeyAuthenticationScheme"/> scheme.</summary>
    public const string ApiKeyKind = "squid:api_key_kind";

    /// <summary>The account's <c>SignInVersion</c> when a web sign-in was made; only on identities a JWT sign-in produces. Sign-ins issued before it existed carry none, which counts as 0.</summary>
    public const string SignInVersion = "squid:sign_in_version";

    /// <summary>Standard OIDC/JWT Authentication Methods References claim (e.g. <c>pwd</c>, <c>mfa</c>, <c>totp</c>).</summary>
    public const string AuthMethod = "amr";

    /// <summary>Standard Unix-seconds timestamp recording when authentication completed.</summary>
    public const string AuthTime = "auth_time";

    /// <summary>The MFA factor type that satisfied the second factor (e.g. <c>totp</c>).</summary>
    public const string MfaFactor = "squid:mfa_factor";

    /// <summary>The instance's <c>two_factor_policy_version</c> at MFA JWT issuance time.</summary>
    public const string MfaPolicyVersion = "squid:mfa_policy_version";
}
