using System.Security.Cryptography;
using Squid.CloudAuth.Google;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.GcpGke;

/// <summary>
/// Signs the service account in at its token endpoint for the scopes gke-gcloud-auth-plugin asks for, turning a refusal or
/// an unreachable endpoint into a message that says which sign-in failed and why (the cause explained, Google's text kept).
/// </summary>
public static class GoogleSignIn
{
    public static async Task<GoogleAccessToken> TokenAsync(HttpClient http, TimeProvider clock, GoogleServiceAccount account, CancellationToken ct)
    {
        var step = $"signing in {account.Describe()} at {account.TokenUri}";
        var assertion = Assertion(account, clock.GetUtcNow());

        try
        {
            return await new GoogleTokenClient(http, clock).RequestTokenAsync(account.TokenEndpoint, assertion, ct).ConfigureAwait(false);
        }
        catch (GoogleServiceException refused)
        {
            throw new KubeCredentialException($"{GoogleErrors.Explain(refused, account.Key.ClientEmail)} (while {step}; Google said: {refused.Message})");
        }
        catch (Exception unreachable) when (unreachable is HttpRequestException || (unreachable is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw Unreachable("Google", account.TokenEndpoint, step, unreachable.Message);
        }
    }

    internal static KubeCredentialException Unreachable(string service, Uri endpoint, string step, string reason) => new($"Squid could not reach {service} at {endpoint} while {step}: {reason.TrimEnd('.')}. Check that the Squid server can reach Google Cloud (proxy, firewall, DNS).");

    private static string Assertion(GoogleServiceAccount account, DateTimeOffset now)
    {
        try
        {
            return GoogleJwtBearer.ServiceAccountAssertion(account.Key, account.TokenUri, GoogleEndpoints.GkeScopes, now);
        }
        catch (Exception unreadable) when (unreadable is CryptographicException or ArgumentException)
        {
            throw new KubeCredentialException($"the private key in the JSON key of {account.Describe()} cannot be read: it is damaged or not a PEM RSA key. Upload the service account's JSON key file as Google Cloud created it.");
        }
    }
}
