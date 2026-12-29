using Squid.Message.Models.Apps;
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
        ServerHttpsProblems.NotOurs => NotOurs(detail),
        ServerHttpsProblems.NameNotFound => $"{detail} does not lead anywhere. In the DNS of the domain, let *.{domain} point to the server; it can take an hour until everybody sees it. Then try again.",
        ServerHttpsProblems.NotReachable => $"This server cannot be reached from the internet at {detail}, so it cannot get a certificate. Check that *.{domain} points to it and that a firewall lets ports 80 and 443 in. The apps are still at their other address.",
        ServerHttpsProblems.NotAllowedByDomain => "The CAA record of the domain does not allow certificates of Let's Encrypt. Allow letsencrypt.org there, then try again.",
        ServerHttpsProblems.LimitReached => "Let's Encrypt has had too many requests for this domain. Try again in an hour.",
        ServerHttpsProblems.NoCertificate => "No certificate arrived in time. Check that the server reaches the internet, then try again.",
        ServerHttpsProblems.ServerDidNotAnswer => $"The server did not say how it went{(string.IsNullOrEmpty(detail) ? string.Empty : $": {detail.TrimEnd('.')}")}. {MayBeOpen}",
        ServerHttpsProblems.WebServerGone => "The web server that gives the apps their https addresses is not on the server any more. The apps are still at their other address. Turn https on again, or give back the ports.",
        ServerHttpsProblems.WebServerStopped => "The web server that gives the apps their https addresses does not run. The apps are still at their other address. Turn https on again, or give back the ports; 'docker logs squid-proxy' on the server says why it stopped.",
        ServerHttpsProblems.WebServerNotRenewed => "The newer web server did not start, so the one before runs on and the addresses work as they did. Try again later; the log of Squid says more.",
        ServerHttpsProblems.Interrupted => $"Squid stopped before this was done. {MayBeOpen}",
        _ => "It did not work. Try again; if it keeps happening, look at Docker on the server."
    };

    /// <summary>Of one app, for a person who may know nothing of its server.</summary>
    public static string OfApp(string code, string host) => code switch
    {
        null => null,
        ServerHttpsProblems.NameNotFound => $"{host} does not lead anywhere yet. The DNS of the domain has to point there; ask whoever looks after the server.",
        ServerHttpsProblems.NotReachable => $"The server cannot be reached from the internet at {host}, so it cannot get a certificate. Ask whoever looks after the server.",
        ServerHttpsProblems.NotAllowedByDomain => "The domain does not allow certificates of Let's Encrypt. Ask whoever looks after the domain.",
        ServerHttpsProblems.LimitReached => "Let's Encrypt has had too many requests for this domain. The address can come by itself in some hours.",
        ServerHttpsProblems.WebServerGone or ServerHttpsProblems.WebServerStopped or ServerHttpsProblems.PortTaken or ServerHttpsProblems.NotOurs or ServerHttpsProblems.NoDocker => "The web server that gives the app this address does not run. Ask whoever looks after the server; publishing again does not help.",
        AppHttpsProblems.CertificateEnding => $"The address works now, but its certificate ends soon and was not renewed. Whoever looks after the server should check that {host} still leads to it and that ports 80 and 443 are open.",
        AppHttpsProblems.AppNotThere => "The server did not find the app as Squid left it. Publish it again.",
        _ => "The server could not set the address up. Publish the app again; if that does not help, ask whoever looks after the server."
    };

    private const string MayBeOpen = "Ports 80 and 443 of the server may be open now. Try again, or turn https off, which closes them.";

    // Also what is left of a server that was deleted in Squid and added again.
    private static string NotOurs(string detail)
    {
        var things = (detail ?? string.Empty).Split(", ").Select(t => t.Split(' ', 2)).Where(t => t.Length == 2).ToList();
        var commands = things.Select(t => t[0] == "container" ? $"docker rm -f {t[1]}" : $"docker {t[0]} rm {t[1]}");

        return $"On the server there is already: {detail}. This Squid did not make it for this server as it is now. If nothing needs it, remove it there with: {string.Join(" && ", commands)}. Then try again.";
    }

    private static string PortTaken(string detail, string domain)
    {
        var parts = (detail ?? string.Empty).Split(' ', 2);
        var holder = parts.Length > 1 ? $"by {parts[1]}" : "by another program";

        return $"Port {parts[0]} on the server is already used {holder}, and Squid does not stop what is not its own. Free the port and try again, or let that program pass names under {domain} on to the apps' ports.";
    }
}
