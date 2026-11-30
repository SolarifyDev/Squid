using Squid.CloudAuth.Azure;
using Squid.Core.Services.Http;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// Proves an Azure service principal by signing it in at Microsoft Entra ID (the OAuth client-credentials token request):
/// with its client secret, or for an OIDC account with its federated token. Uses the public cloud authority. The request
/// is made by the token client squid-calamari's AKS credential plugin uses (Squid.CloudAuth), so both sign in the same way.
/// </summary>
public class AzureCredentialTester(ISquidHttpClientFactory httpClientFactory) : IAccountCredentialTester
{
    public const string Authority = "https://login.microsoftonline.com";
    private const string Scope = "https://management.azure.com/.default";

    public bool CanTest(AccountType accountType) => accountType is AccountType.AzureServicePrincipal or AccountType.AzureOidc;

    public Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct) => credentials switch
    {
        AzureServicePrincipalCredentials sp => SignInAsync(AzureClientCredential.WithSecret(sp.TenantId, sp.ClientId, sp.Key), ct),
        AzureOidcCredentials oidc => SignInAsync(AzureClientCredential.WithFederatedToken(oidc.TenantId, oidc.ClientId, oidc.Jwt), ct),
        _ => Task.FromResult(CredentialTestResults.Failed("The account has no Azure credentials to test."))
    };

    private async Task<ConnectionTestResult> SignInAsync(AzureClientCredential credential, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(credential.TenantId) || string.IsNullOrWhiteSpace(credential.ClientId)) return CredentialTestResults.Failed("Enter the tenant id and the application (client) id.");

        using var client = httpClientFactory.CreateClient();

        try
        {
            await new AzureTokenClient(client, new Uri(Authority)).SignInAsync(credential, Scope, ct).ConfigureAwait(false);

            return CredentialTestResults.Passed($"Azure signed in application {credential.ClientId} in tenant {credential.TenantId}.", credential.ClientId);
        }
        catch (AzureServiceException refused)
        {
            return CredentialTestResults.Failed(refused.Explanation, refused.Description);
        }
    }
}
