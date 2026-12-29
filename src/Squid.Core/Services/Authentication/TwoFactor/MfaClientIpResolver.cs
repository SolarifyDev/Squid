using System.Net;
using Microsoft.AspNetCore.Http;
using Squid.Core.Settings.Authentication;

namespace Squid.Core.Services.Authentication.TwoFactor;

public sealed class MfaClientIpResolver : IMfaClientIpResolver
{
    private const string ForwardedForHeader = "X-Forwarded-For";

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly List<IPAddress> _trustedAddresses = [];
    private readonly List<IPNetwork> _trustedNetworks = [];
    private int _untrustedProxyWarningLogged;

    public MfaClientIpResolver(
        TwoFactorAuthenticationSetting setting,
        IHttpContextAccessor httpContextAccessor = null)
    {
        if (setting == null)
            throw new ArgumentNullException(nameof(setting));

        _httpContextAccessor = httpContextAccessor;
        ParseTrustedProxies(setting.TrustedProxies);
    }

    public string ResolveClientIp()
    {
        var httpContext = _httpContextAccessor?.HttpContext;
        if (httpContext == null)
            return null;

        var remoteIp = NormalizeIp(httpContext.Connection?.RemoteIpAddress);
        if (remoteIp == null)
            return null;

        if (!IsTrustedProxy(remoteIp))
        {
            if (_trustedAddresses.Count == 0
                && _trustedNetworks.Count == 0
                && httpContext.Request?.Headers?.ContainsKey(ForwardedForHeader) == true
                && Interlocked.Exchange(ref _untrustedProxyWarningLogged, 1) == 0)
            {
                Log.Warning(
                    "Received {Header} header from {RemoteIp} while Authentication:TwoFactor:TrustedProxies is empty. " +
                    "MFA IP rate limiting will bucket requests by the proxy address until TrustedProxies is configured.",
                    ForwardedForHeader,
                    remoteIp);
            }

            return remoteIp.ToString();
        }

        var forwardedEntries = ExtractForwardedEntries(httpContext);
        if (forwardedEntries.Count == 0)
            return remoteIp.ToString();

        for (var i = forwardedEntries.Count - 1; i >= 0; i--)
        {
            if (!TryParseNormalizedIp(forwardedEntries[i], out var candidate))
                break;

            if (!IsTrustedProxy(candidate))
                return candidate.ToString();
        }

        return remoteIp.ToString();
    }

    private void ParseTrustedProxies(IEnumerable<string> trustedProxies)
    {
        if (trustedProxies == null)
            return;

        foreach (var rawEntry in trustedProxies)
        {
            if (string.IsNullOrWhiteSpace(rawEntry))
                continue;

            var entry = rawEntry.Trim();

            if (entry.Contains('/'))
            {
                if (IPNetwork.TryParse(entry, out var network))
                    _trustedNetworks.Add(NormalizeNetwork(network));

                continue;
            }

            if (IPAddress.TryParse(entry, out var address))
                _trustedAddresses.Add(NormalizeIp(address));
        }
    }

    private bool IsTrustedProxy(IPAddress address)
    {
        if (address == null)
            return false;

        foreach (var trusted in _trustedAddresses)
        {
            if (trusted.Equals(address))
                return true;
        }

        foreach (var network in _trustedNetworks)
        {
            if (network.BaseAddress.AddressFamily == address.AddressFamily && network.Contains(address))
                return true;
        }

        return false;
    }

    private static List<string> ExtractForwardedEntries(HttpContext httpContext)
    {
        var entries = new List<string>();
        var headers = httpContext.Request?.Headers;
        if (headers == null || !headers.TryGetValue(ForwardedForHeader, out var values))
            return entries;

        foreach (var headerValue in values)
        {
            if (string.IsNullOrWhiteSpace(headerValue))
                continue;

            var parts = headerValue.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var part in parts)
            {
                if (!string.IsNullOrWhiteSpace(part))
                    entries.Add(part);
            }
        }

        return entries;
    }

    private static bool TryParseNormalizedIp(string raw, out IPAddress normalized)
    {
        normalized = null;

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var trimmed = raw.Trim();

        if (!IPAddress.TryParse(trimmed, out var parsed))
        {
            if (!IPEndPoint.TryParse(trimmed, out var endPoint))
                return false;

            parsed = endPoint.Address;
        }

        normalized = NormalizeIp(parsed);
        return normalized != null;
    }

    private static IPAddress NormalizeIp(IPAddress address)
    {
        if (address == null)
            return null;

        return address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
    }

    private static IPNetwork NormalizeNetwork(IPNetwork network)
    {
        if (network.BaseAddress.IsIPv4MappedToIPv6 && network.PrefixLength >= 96)
            return new IPNetwork(network.BaseAddress.MapToIPv4(), network.PrefixLength - 96);

        return network;
    }
}
