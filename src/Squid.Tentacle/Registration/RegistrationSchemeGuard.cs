using Squid.Message.Hardening;
using Serilog;

namespace Squid.Tentacle.Registration;

/// <summary>
/// Single guard for "registration attaches a credential (ApiKey / BearerToken) to ServerUrl": shared by the Listening, Polling and
/// Kubernetes-agent registration paths so every one of them enforces the same scheme rules. http:// + credential is mode-dependent
/// (Off silent, Warn default = allow + loud warning, Strict = refuse); an empty / malformed / non-http(s) URL always throws.
/// </summary>
internal static class RegistrationSchemeGuard
{
    public const string EnforcementEnvVar = "SQUID_REGISTER_HTTPS_ENFORCEMENT";

    public static void EnsureForCurrentEnvironment(string serverUrl, bool hasSecret)
    {
        EnsureSchemeSafeForSecret(serverUrl, hasSecret, EnforcementModeReader.Read(EnforcementEnvVar));
    }

    public static void EnsureSchemeSafeForSecret(string serverUrl, bool hasSecret, EnforcementMode mode)
    {
        if (string.IsNullOrWhiteSpace(serverUrl))
            throw new InvalidOperationException(
                $"ServerUrl is empty or whitespace. Set it to 'https://<squid-server>:7078' or similar. " +
                $"This rejection is unconditional regardless of the {EnforcementEnvVar} mode — an empty " +
                "URL can't reach any server.");

        if (!Uri.TryCreate(serverUrl, UriKind.Absolute, out var uri))
            throw new InvalidOperationException(
                $"ServerUrl '{serverUrl}' is not a valid absolute URL. Expected format: " +
                $"'https://<host>:<port>'. Unconditional rejection regardless of {EnforcementEnvVar}.");

        var scheme = uri.Scheme.ToLowerInvariant();

        if (scheme == "https") return;

        if (scheme != "http")
            throw new InvalidOperationException(
                $"ServerUrl '{serverUrl}' uses scheme '{uri.Scheme}' — only http/https are supported. " +
                $"Unconditional rejection regardless of {EnforcementEnvVar}.");

        // http:// without a credential is permitted — no cleartext secret risk.
        if (!hasSecret) return;

        EnforceHttpWithSecret(serverUrl, mode);
    }

    private static void EnforceHttpWithSecret(string serverUrl, EnforcementMode mode)
    {
        switch (mode)
        {
            case EnforcementMode.Off:
                return;

            case EnforcementMode.Warn:
                Log.Warning(
                    "ServerUrl '{ServerUrl}' uses http:// with a credential attached — the credential " +
                    "(ApiKey or BearerToken) ships in cleartext over the wire. Backward-compat mode " +
                    "(default); set {EnvVar}=strict to refuse this combination, or fix the ServerUrl " +
                    "to use https://.",
                    serverUrl, EnforcementEnvVar);
                return;

            case EnforcementMode.Strict:
                throw new InvalidOperationException(
                    $"ServerUrl '{serverUrl}' uses http:// but registration attaches a credential " +
                    "(ApiKey or BearerToken) — the secret would ship in cleartext. Fix the ServerUrl " +
                    $"to use https://. To suppress this rejection, set {EnforcementEnvVar}=warn (allow + " +
                    $"log warning) or {EnforcementEnvVar}=off (silent).");

            default:
                throw new ArgumentOutOfRangeException(nameof(mode), mode, "Unrecognised EnforcementMode");
        }
    }
}
