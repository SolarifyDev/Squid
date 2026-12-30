namespace Squid.Core.Settings.Git;

/// <summary>Limits and network policy for reading Git repositories. Code defaults; an optional <c>GitSource</c> section overrides them.</summary>
public class GitSourceSetting : IConfigurationSetting
{
    public const string SectionName = "GitSource";
    public const int DefaultCommandTimeoutSeconds = 300;
    public const int DefaultMaxSizeMegabytes = 500;
    public const int DefaultMaxFiles = 50_000;

    private int _commandTimeoutSeconds = DefaultCommandTimeoutSeconds;
    private int _maxSizeMegabytes = DefaultMaxSizeMegabytes;
    private int _maxFiles = DefaultMaxFiles;

    public GitSourceSetting() { }

    public GitSourceSetting(IConfiguration configuration)
    {
        configuration.GetSection(SectionName).Bind(this);
    }

    /// <summary>
    /// Hosts the operator vouches for, exact or <c>*.suffix</c>: they may resolve to an address refused otherwise, and are reached through the server's
    /// HTTPS proxy when it has one. Any other host is reached directly, at the address that was checked.
    /// </summary>
    public List<string> TrustedHosts { get; set; } = [];

    /// <summary>Exact HTTPS origins allowed to receive each Git account's credentials. Network trust alone never grants access.</summary>
    /// <example>GitSource__CredentialOrigins__7__0=https://git.example.com allows account 7 on that host over port 443.</example>
    public Dictionary<int, string[]> CredentialOrigins { get; set; } = [];

    public bool AllowsCredentials(int accountId, Uri repository) =>
        CredentialOrigins.TryGetValue(accountId, out var origins) && origins != null &&
        origins.Any(origin => Uri.TryCreate(origin, UriKind.Absolute, out var allowed)
            && allowed.Scheme == Uri.UriSchemeHttps && allowed.UserInfo.Length == 0
            && allowed.PathAndQuery == "/" && allowed.Fragment.Length == 0
            && allowed.Port == repository.Port && allowed.IdnHost.Equals(repository.IdnHost, StringComparison.OrdinalIgnoreCase));

    /// <summary>How long one Git command may run. Values &lt;= 0 are ignored, as for the limits below.</summary>
    public int CommandTimeoutSeconds
    {
        get => _commandTimeoutSeconds;
        set { if (value > 0) _commandTimeoutSeconds = value; }
    }

    /// <summary>Cap on what is downloaded, and separately on the files' total size once unpacked.</summary>
    public int MaxSizeMegabytes
    {
        get => _maxSizeMegabytes;
        set { if (value > 0) _maxSizeMegabytes = value; }
    }

    public int MaxFiles
    {
        get => _maxFiles;
        set { if (value > 0) _maxFiles = value; }
    }

    public TimeSpan CommandTimeout => TimeSpan.FromSeconds(CommandTimeoutSeconds);

    public long MaxSizeBytes => MaxSizeMegabytes * 1024L * 1024L;

    public bool Trusts(string host) => TrustedHosts.Any(trusted => Matches(host, trusted));

    private static bool Matches(string host, string trusted)
    {
        if (trusted.StartsWith("*.", StringComparison.Ordinal)) return host.EndsWith(trusted[1..], StringComparison.OrdinalIgnoreCase);

        return string.Equals(host, trusted, StringComparison.OrdinalIgnoreCase);
    }
}
