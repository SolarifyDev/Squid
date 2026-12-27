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
    public static Task<GitProcessOptions> PrepareAsync(Uri url, bool publicOnly, GitSourceSetting setting, CancellationToken ct) => PrepareAsync(url, publicOnly, setting, Dns.GetHostAddressesAsync, ct);

    /// <summary>Resolves names through <paramref name="resolve"/> (the system resolver in production).</summary>
    internal static async Task<GitProcessOptions> PrepareAsync(Uri url, bool publicOnly, GitSourceSetting setting, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        var options = new GitProcessOptions(setting.CommandTimeout) { MaxDirectoryBytes = setting.MaxSizeBytes };
        var host = url.IdnHost.TrimEnd('.');

        if (setting.Trusts(host)) return options with { UseProxy = true };

        var addresses = await ResolveAsync(host, resolve, ct).ConfigureAwait(false);

        EnsureAllowed(host, addresses, publicOnly);

        return IPAddress.TryParse(host, out _) ? options : options with { Resolve = ResolveEntry(url, addresses) };
    }

    // For a public source a name nobody knows and a name inside the network get the same answer, so that it does not tell which names exist inside.
    private static void EnsureAllowed(string host, IPAddress[] addresses, bool publicOnly)
    {
        if (publicOnly && (addresses.Length == 0 || !addresses.All(RestrictedAddresses.IsPublic)))
            throw new GitSourceException(GitSourceErrorKind.HostNotPublic, host);

        if (addresses.Length == 0)
            throw new GitSourceException(GitSourceErrorKind.HostNotFound);

        if (addresses.Any(a => RestrictedAddresses.IsLoopback(a) || RestrictedAddresses.IsRestricted(a)))
            throw new GitSourceException(GitSourceErrorKind.AddressDenied);
    }

    // The name stays in the address, so TLS still checks the certificate against it.
    internal static string ResolveEntry(Uri url, IEnumerable<IPAddress> addresses)
        => $"{url.IdnHost}:{url.Port}:{string.Join(',', addresses.Select(a => a.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{a}]" : a.ToString()))}";

    private static async Task<IPAddress[]> ResolveAsync(string host, Func<string, CancellationToken, Task<IPAddress[]>> resolve, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal)) return [literal];

        try
        {
            return await resolve(host, ct).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return [];
        }
    }
}
