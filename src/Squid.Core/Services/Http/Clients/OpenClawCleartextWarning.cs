using System.Collections.Concurrent;
using Serilog;

namespace Squid.Core.Services.Http.Clients;

/// <summary>
/// An OpenClaw gateway token is a bearer credential: over plain http anyone on the path can read it. The URL is
/// admin-configured and an on-prem gateway on http is a working setup, so this only warns (once per host) and never refuses.
/// A loopback gateway is exempt: the token never leaves the machine.
/// </summary>
internal static class OpenClawCleartextWarning
{
    private static readonly ConcurrentDictionary<string, bool> Warned = new(StringComparer.OrdinalIgnoreCase);

    internal static bool WarnIfCleartext(string url, string token)
    {
        if (string.IsNullOrEmpty(token) || !IsCleartextRemote(url, out var host)) return false;

        if (Warned.TryAdd(host, true))
            Log.Warning("[OpenClaw] A gateway token is being sent over cleartext http to {Host}. Use an https base URL so the token cannot be read on the network", host);

        return true;
    }

    internal static bool HasWarned(string authority) => Warned.ContainsKey(authority);

    private static bool IsCleartextRemote(string url, out string host)
    {
        host = null;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || uri.IsLoopback) return false;

        host = uri.Authority;

        return true;
    }
}
