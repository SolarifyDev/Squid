using System.Net;
using System.Net.Sockets;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.Http;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;

namespace Squid.Core.Services.Git;

/// <summary>Decides how Git may reach a host: a trusted one as the server is configured, any other directly at addresses checked here.</summary>
internal static class GitConnectionPolicy
{
    public static Task<GitProcessOptions> PrepareAsync(Uri url, GitSourceSetting setting, CancellationToken ct) => PrepareAsync(url, setting, Dns.GetHostAddressesAsync, ct);

    /// <summary>Resolves names through <paramref name="resolve"/> (the system resolver in production).</summary>
    internal static async Task<GitProcessOptions> PrepareAsync(Uri url, GitSourceSetting setting, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        var options = new GitProcessOptions(setting.CommandTimeout) { MaxDirectoryBytes = setting.MaxSizeBytes };
        var host = url.IdnHost.TrimEnd('.');

        if (setting.Trusts(host)) return options with { UseProxy = true };

        var addresses = await ResolveAsync(host, resolve, ct).ConfigureAwait(false);

        if (addresses.Any(a => RestrictedAddresses.IsLoopback(a) || RestrictedAddresses.IsRestricted(a)))
            throw new GitSourceException(GitSourceErrorKind.AddressDenied);

        return IPAddress.TryParse(host, out _) ? options : options with { Resolve = ResolveEntry(url, addresses) };
    }

    // The name stays in the address, so TLS still checks the certificate against it.
    internal static string ResolveEntry(Uri url, IEnumerable<IPAddress> addresses)
        => $"{url.IdnHost}:{url.Port}:{string.Join(',', addresses.Select(a => a.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{a}]" : a.ToString()))}";

    private static async Task<IPAddress[]> ResolveAsync(string host, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];

        try
        {
            var addresses = await resolve(host, ct).ConfigureAwait(false);

            if (addresses.Length > 0) return addresses;
        }
        catch (SocketException)
        {
            // Reported below, like a name without an address.
        }

        throw new GitSourceException(GitSourceErrorKind.HostNotFound);
    }
}
