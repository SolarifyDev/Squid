namespace Squid.CloudAuth.Google;

/// <summary>Plain-language causes for the errors Google's token endpoint answers a service account sign-in with.</summary>
public static class GoogleErrors
{
    public static string Explain(GoogleServiceException refused, string clientEmail) => refused.Error switch
    {
        "invalid_grant" when Mentions(refused, "Invalid JWT Signature") => $"Google rejected the key's signature: invalid_grant — the key was deleted or disabled, or it is not a key of {clientEmail}. Create a new JSON key for the service account and update the Google Cloud account.",
        "invalid_grant" when Mentions(refused, "account not found") || Mentions(refused, "Invalid email or User ID") => $"Google does not know service account {clientEmail}: invalid_grant — it was deleted or disabled. Enable it, or upload a key of an existing service account to the Google Cloud account.",
        "invalid_grant" when Mentions(refused, "Token must be a short-lived token") || Mentions(refused, "iat and exp") => "Google rejected the assertion's validity period: invalid_grant — the Squid server's clock is wrong. Synchronise the server's clock (NTP).",
        _ => $"Google refused the key of {clientEmail}: {refused.Error} — {FirstLine(refused.Description)}"
    };

    private static bool Mentions(GoogleServiceException refused, string text) => refused.Description.Contains(text, StringComparison.OrdinalIgnoreCase);

    internal static string FirstLine(string text) => (text ?? string.Empty).Split('\n')[0].Trim();
}
