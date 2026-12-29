namespace Squid.Core.Settings.Publishing;

/// <summary>The web server that gives the apps of a server their https address. Code defaults only.</summary>
public class HttpsProxySetting : IConfigurationSetting
{
    /// <summary>The same as for a website, so a server fetches one image.</summary>
    public string Image { get; set; } = "caddy:2.11.9";

    /// <summary>Who issues the certificates (ACME).</summary>
    public string Authority { get; set; } = "https://acme-v02.api.letsencrypt.org/directory";

    /// <summary>Its test service, asked first: failed tries at the real one are limited, and count for every app of the domain.</summary>
    public string TestAuthority { get; set; } = "https://acme-staging-v02.api.letsencrypt.org/directory";

    /// <summary>How long the test certificate may take.</summary>
    public TimeSpan CertificatePatience { get; set; } = TimeSpan.FromSeconds(60);

    public int MemoryMegabytes { get; set; } = 256;

    /// <summary>How long the server may take in all, waiting for a deployment on it included. Then the script is stopped.</summary>
    public TimeSpan Patience { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long an app that was deployed may take to get its address, waiting for another deployment on the server included. The app is online meanwhile, and the address can still come later.</summary>
    public TimeSpan AppPatience { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a visitor waits, instead of seeing an error, while a new version of an app takes over.</summary>
    public TimeSpan VisitorPatience { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>When the web server is told again which name leads to which app, after it did not work, a certificate was still missing, or a deployment had not ended.</summary>
    public TimeSpan AppsRetry { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>When it is told again after all went well: what was changed on the server by hand comes back, and names of deleted apps go.</summary>
    public TimeSpan AppsRepeat { get; set; } = TimeSpan.FromHours(1);

    /// <summary>After this, a request whose Squid server stopped is taken for lost, and a person can ask again. Longer than <see cref="Patience"/>, so the two never meet on the server.</summary>
    public TimeSpan LostAfter { get; set; } = TimeSpan.FromMinutes(15);
}
