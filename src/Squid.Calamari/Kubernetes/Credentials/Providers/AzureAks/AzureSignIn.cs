using Squid.CloudAuth.Azure;

namespace Squid.Calamari.Kubernetes.Credentials.Providers.AzureAks;

/// <summary>
/// Signs the application in at Microsoft Entra ID for one scope, turning a refusal or an unreachable endpoint into a
/// message that says which sign-in failed and why (the AADSTS code explained, Entra ID's own text kept).
/// </summary>
public static class AzureSignIn
{
    public static async Task<AzureAccessToken> TokenAsync(HttpClient http, TimeProvider clock, AzureAksIdentity identity, KubeCredentialRequest request, string scope, CancellationToken ct)
    {
        var client = new AzureTokenClient(http, identity.AuthorityHost, clock);
        var step = $"signing in {identity.Describe()} for {scope}";

        try
        {
            return await client.RequestTokenAsync(identity.Credential(request), scope, ct).ConfigureAwait(false);
        }
        catch (AzureServiceException refused)
        {
            throw new KubeCredentialException($"{refused.Explanation} (while {step}; Microsoft Entra ID said: {refused.Message})");
        }
        catch (Exception unreachable) when (unreachable is HttpRequestException || (unreachable is TaskCanceledException && !ct.IsCancellationRequested))
        {
            throw Unreachable("Microsoft Entra ID", client.TokenEndpoint(identity.TenantId), step, unreachable.Message);
        }
    }

    internal static KubeCredentialException Unreachable(string service, Uri endpoint, string step, string reason) => new($"Squid could not reach {service} at {endpoint} while {step}: {reason.TrimEnd('.')}. Check that the Squid server can reach Azure (proxy, firewall, DNS).");
}
