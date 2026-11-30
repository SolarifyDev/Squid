namespace Squid.CloudAuth.Azure;

/// <summary>Plain-language causes for the AADSTS codes Microsoft Entra ID answers a client credentials sign-in with.</summary>
public static class AzureErrors
{
    public static string Explain(string code, string description) => code switch
    {
        "AADSTS7000215" => "Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id.",
        "AADSTS7000222" => "Azure rejected the client secret: AADSTS7000222 — the secret has expired.",
        "AADSTS700016" => "Azure does not know this application (client) id in the tenant: AADSTS700016.",
        "AADSTS90002" => "Azure does not know this tenant: AADSTS90002 — check the tenant id.",
        "AADSTS900023" => "The tenant id is not valid: AADSTS900023.",
        "AADSTS700024" or "AADSTS700027" or "AADSTS70021" => $"Azure rejected the federated token: {code} — it has expired or does not match the application's federated credential.",
        _ => $"Azure refused the sign-in: {FirstLine(description)}"
    };

    internal static string FirstLine(string text) => (text ?? string.Empty).Split('\n')[0].Trim();
}
