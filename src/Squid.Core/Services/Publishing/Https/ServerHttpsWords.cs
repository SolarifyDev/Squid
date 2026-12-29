using Squid.Message.Models.Machines;

namespace Squid.Core.Services.Publishing.Https;

/// <summary>What happened and what helps, for a person who knows their server but not certificates.</summary>
public static class ServerHttpsWords
{
    public static string Of(string code, string detail, string domain) => code switch
    {
        null => null,
        ServerHttpsProblems.NoDocker => "Docker on the server does not answer. Start it, then try again.",
        ServerHttpsProblems.ImageUnavailable => $"The server could not fetch {detail}. Check that it reaches the internet, then try again.",
        ServerHttpsProblems.PortTaken => PortTaken(detail, domain),
        ServerHttpsProblems.NotOurs => $"There is a {detail} on the server that Squid did not make for it. Remove it if nothing needs it, then try again.",
        ServerHttpsProblems.NameNotFound => $"{detail} does not lead anywhere. In the DNS of the domain, let *.{domain} point to the server; it can take an hour until everybody sees it. Then try again.",
        ServerHttpsProblems.NotReachable => $"This server cannot be reached from the internet at {detail}, so it cannot get a certificate. Check that *.{domain} points to it and that a firewall lets ports 80 and 443 in. The apps are still at their other address.",
        ServerHttpsProblems.NotAllowedByDomain => "The CAA record of the domain does not allow certificates of Let's Encrypt. Allow letsencrypt.org there, then try again.",
        ServerHttpsProblems.LimitReached => "Let's Encrypt has had too many requests for this domain. Try again in an hour.",
        ServerHttpsProblems.NoCertificate => "No certificate arrived in time. Check that the server reaches the internet, then try again.",
        ServerHttpsProblems.ServerDidNotAnswer => $"The server did not say how it went. {detail}".TrimEnd(),
        ServerHttpsProblems.Interrupted => "Squid stopped while it was working on this. Try again.",
        _ => "It did not work. Try again; if it keeps happening, look at Docker on the server."
    };

    private static string PortTaken(string detail, string domain)
    {
        var parts = (detail ?? string.Empty).Split(' ', 2);
        var holder = parts.Length > 1 ? $"by {parts[1]}" : "by another program";

        return $"Port {parts[0]} on the server is already used {holder}, and Squid does not stop what is not its own. Free the port and try again, or let that program pass names under {domain} on to the apps' ports.";
    }
}
