namespace Squid.CloudAuth.Azure;

/// <summary>
/// A Microsoft Entra ID application (service principal) signing in with the OAuth 2.0 client credentials grant: with its
/// client secret, or with a client assertion (a federated token from an OIDC issuer the application trusts).
/// </summary>
public sealed record AzureClientCredential(string TenantId, string ClientId, string ClientSecret, string ClientAssertion)
{
    public static AzureClientCredential WithSecret(string tenantId, string clientId, string clientSecret) => new(tenantId, clientId, clientSecret ?? string.Empty, null);

    public static AzureClientCredential WithFederatedToken(string tenantId, string clientId, string federatedToken) => new(tenantId, clientId, null, federatedToken ?? string.Empty);

    public bool UsesAssertion => ClientAssertion != null;
}
