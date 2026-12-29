using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Squid.Core.Services.Http;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>Under which domain the apps of a server get their names.</summary>
public static class HttpsDomains
{
    /// <summary>A free service of somebody else whose names lead to the IP address in them.</summary>
    public const string NamesFromIp = "sslip.io";

    // A whole name has 253 characters, and an app's own part of it up to 63 and a dot.
    public const int MaxLength = 253 - 64;

    private static readonly Regex Plain = new(@"^(?:[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z](?:[a-z0-9-]{0,61}[a-z0-9])\z", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>The domain as it is stored. Exactly one of the two is given.</summary>
    public static string Read(string baseDomain, string publicIp)
    {
        if (string.IsNullOrWhiteSpace(baseDomain) == string.IsNullOrWhiteSpace(publicIp))
            throw new ServerHttpsRefusedException("give either a domain or the public IP address of the server.");

        return string.IsNullOrWhiteSpace(publicIp) ? FromDomain(baseDomain.Trim().ToLowerInvariant()) : FromIp(publicIp.Trim());
    }

    private static string FromDomain(string domain)
    {
        if (domain.Length > MaxLength || !Plain.IsMatch(domain))
            throw new ServerHttpsRefusedException("give a domain such as apps.example.com, without a star, a port or https://.");

        return domain;
    }

    // Only the usual way to write one: "1.2.3" and "0x7f.1" are addresses for .NET too.
    private static string FromIp(string text)
    {
        if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork || address.ToString() != text)
            throw new ServerHttpsRefusedException("give the public IP address of the server as four numbers, such as 198.12.34.56.");

        if (!RestrictedAddresses.IsPublic(address))
            throw new ServerHttpsRefusedException($"{text} is not an address on the internet, so no certificate can be issued for it.");

        return $"{text.Replace('.', '-')}.{NamesFromIp}";
    }
}
