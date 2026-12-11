using System.Security.Cryptography.X509Certificates;
using Squid.Core.Settings.SelfCert;

namespace Squid.Core.Halibut;

/// <summary>
/// The thumbprints the server's certificate rotation is about: the one it presents now, the one it will present after a promotion,
/// and the ones it has retired. Read from <see cref="SelfCertSetting"/>; a rotation that is not configured, or whose next certificate
/// cannot be loaded, leaves <see cref="Next"/> empty and the server exactly as it was (it never fails startup).
/// </summary>
public interface IServerCertificateIdentity : ISingletonDependency
{
    /// <summary>Thumbprint of the certificate presented now; empty when no identity is configured.</summary>
    string Current { get; }

    /// <summary>Thumbprint of the certificate configured to take over; null when no rotation is in progress.</summary>
    string Next { get; }

    IReadOnlyList<string> Retired { get; }
}

public sealed class ServerCertificateIdentity : IServerCertificateIdentity
{
    private readonly Lazy<Resolved> _resolved;

    public ServerCertificateIdentity(SelfCertSetting setting)
    {
        _resolved = new Lazy<Resolved>(() => Resolve(setting));
    }

    public string Current => _resolved.Value.Current;

    public string Next => _resolved.Value.Next;

    public IReadOnlyList<string> Retired => _resolved.Value.Retired;

    internal static Resolved Resolve(SelfCertSetting setting)
    {
        var current = ThumbprintOf(setting.Base64, setting.Password, "SelfCert") ?? string.Empty;
        var next = ThumbprintOf(setting.NextBase64, setting.NextPassword, "SelfCert:Next");
        var retired = ParseList(setting.Retired).Where(r => !string.Equals(r, current, StringComparison.OrdinalIgnoreCase)).ToList();

        if (string.Equals(next, current, StringComparison.OrdinalIgnoreCase))
        {
            Log.Warning("SelfCert:Next is the same certificate as SelfCert; no rotation is in progress");

            next = null;
        }

        return new Resolved(current, next, retired);
    }

    private static string ThumbprintOf(string base64, string password, string settingName)
    {
        if (string.IsNullOrWhiteSpace(base64)) return null;

        try
        {
            using var cert = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(base64), password, X509KeyStorageFlags.MachineKeySet);

            return cert.Thumbprint;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "{Setting} could not be loaded as a certificate; it is ignored", settingName);

            return null;
        }
    }

    private static IEnumerable<string> ParseList(string raw)
        => (raw ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(t => t.ToUpperInvariant());

    internal sealed record Resolved(string Current, string Next, IReadOnlyList<string> Retired);
}
