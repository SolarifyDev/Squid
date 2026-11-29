using System.Text.Json;
using Squid.Core.Services.Http;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;

namespace Squid.Core.Services.Deployments.Account.Testing.Testers;

/// <summary>
/// Proves an Azure service principal by signing it in at Microsoft Entra ID (the OAuth client-credentials token request):
/// with its client secret, or for an OIDC account with its federated token. Uses the public cloud authority.
/// </summary>
public class AzureCredentialTester(ISquidHttpClientFactory httpClientFactory) : IAccountCredentialTester
{
    public const string Authority = "https://login.microsoftonline.com";
    private const string Scope = "https://management.azure.com/.default";

    public bool CanTest(AccountType accountType) => accountType is AccountType.AzureServicePrincipal or AccountType.AzureOidc;

    public Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct) => credentials switch
    {
        AzureServicePrincipalCredentials sp => SignInAsync(sp.TenantId, sp.ClientId, new() { ["client_secret"] = sp.Key ?? string.Empty }, ct),
        AzureOidcCredentials oidc => SignInAsync(oidc.TenantId, oidc.ClientId, new() { ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer", ["client_assertion"] = oidc.Jwt ?? string.Empty }, ct),
        _ => Task.FromResult(CredentialTestResults.Failed("The account has no Azure credentials to test."))
    };

    private async Task<ConnectionTestResult> SignInAsync(string tenantId, string clientId, Dictionary<string, string> secret, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(tenantId) || string.IsNullOrWhiteSpace(clientId)) return CredentialTestResults.Failed("Enter the tenant id and the application (client) id.");

        var form = new Dictionary<string, string>(secret) { ["client_id"] = clientId, ["scope"] = Scope, ["grant_type"] = "client_credentials" };

        using var client = httpClientFactory.CreateClient();
        using var response = await client.PostAsync($"{Authority}/{Uri.EscapeDataString(tenantId)}/oauth2/v2.0/token", new FormUrlEncodedContent(form), ct).ConfigureAwait(false);

        if (response.IsSuccessStatusCode) return CredentialTestResults.Passed($"Azure signed in application {clientId} in tenant {tenantId}.", clientId);

        var (code, description) = ReadError(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));

        return CredentialTestResults.Failed(Explain(code, description), description);
    }

    internal static string Explain(string code, string description) => code switch
    {
        "AADSTS7000215" => "Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id.",
        "AADSTS7000222" => "Azure rejected the client secret: AADSTS7000222 — the secret has expired.",
        "AADSTS700016" => "Azure does not know this application (client) id in the tenant: AADSTS700016.",
        "AADSTS90002" => "Azure does not know this tenant: AADSTS90002 — check the tenant id.",
        "AADSTS900023" => "The tenant id is not valid: AADSTS900023.",
        "AADSTS700024" or "AADSTS700027" or "AADSTS70021" => $"Azure rejected the federated token: {code} — it has expired or does not match the application's federated credential.",
        _ => $"Azure refused the sign-in: {FirstLine(description)}"
    };

    // Entra ID answers {"error":"invalid_client","error_description":"AADSTS7000215: Invalid client secret provided. ..."}.
    private static (string Code, string Description) ReadError(string json)
    {
        try
        {
            var description = JsonDocument.Parse(json).RootElement.TryGetProperty("error_description", out var d) ? d.GetString() ?? string.Empty : json;
            var code = description.StartsWith("AADSTS", StringComparison.Ordinal) ? description.Split(':')[0] : "unknown";

            return (code, description);
        }
        catch (JsonException)
        {
            return ("unknown", json);
        }
    }

    private static string FirstLine(string text) => (text ?? string.Empty).Split('\n')[0].Trim();
}
