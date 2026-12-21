namespace Squid.Core.Services.Git;

/// <summary>
/// Network policy for Run Script's Git source. Repository URLs are anonymous HTTPS only, and link-local (cloud metadata) and loopback hosts
/// are refused so a step editor cannot make the server read a repository from itself or a metadata endpoint. Operators override the policy
/// through the environment variables named here.
/// </summary>
internal sealed class GitRepositoryOptions
{
    public const string AllowLoopbackEnvVar = "SQUID_SCRIPT_GIT_ALLOW_LOOPBACK";
    public const string AllowedHostsEnvVar = "SQUID_SCRIPT_GIT_ALLOWED_HOSTS";

    /// <summary>Loopback repositories are refused by default; this allows them everywhere.</summary>
    public bool AllowLoopback { get; init; }

    /// <summary>
    /// Trusted hosts that may use the configured HTTPS proxy or resolve to a restricted address.
    /// Entries are exact names or <c>*.suffix</c>.
    /// </summary>
    public IReadOnlyList<string> AllowedHosts { get; init; } = [];

    public static GitRepositoryOptions FromEnvironment() => new()
    {
        AllowLoopback = bool.TryParse(Environment.GetEnvironmentVariable(AllowLoopbackEnvVar), out var allowLoopback) && allowLoopback,
        AllowedHosts = (Environment.GetEnvironmentVariable(AllowedHostsEnvVar) ?? string.Empty)
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    };

    internal bool AllowsHost(string host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;

        return AllowedHosts.Any(allowed => allowed.StartsWith("*.", StringComparison.Ordinal)
            ? host.EndsWith(allowed[1..], StringComparison.OrdinalIgnoreCase)
            : string.Equals(host, allowed, StringComparison.OrdinalIgnoreCase));
    }
}
