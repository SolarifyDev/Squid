namespace Squid.Message.Models.Machines;

/// <summary>Whether the apps of a server get an https address.</summary>
public class ServerHttpsDto
{
    /// <summary>One of <see cref="ServerHttpsStates"/>.</summary>
    public string State { get; set; }

    /// <summary>The apps get names under it. Null when it is off.</summary>
    public string BaseDomain { get; set; }

    /// <summary>One of <see cref="ServerHttpsProblems"/>: after a failure, and while it is on, when the web server was not found as it should be.</summary>
    public string Code { get; set; }

    /// <summary>What happened and what helps, in plain words.</summary>
    public string Message { get; set; }

    public DateTimeOffset? ChangedDate { get; set; }

    /// <summary>When the server last said how its web server is. Null while it is not on.</summary>
    public DateTimeOffset? CheckedDate { get; set; }

    /// <summary>Squid has a newer version of the web server for this server. It changes only when a person turns https on once more; the addresses do not answer for some seconds then.</summary>
    public bool HasNewerWebServer { get; set; }

    /// <summary>The names of its apps, which lead nowhere once it is turned off. All of them, also of apps the caller may not see: they are public, and whoever turns it off has to know.</summary>
    public List<string> Names { get; set; } = new();

    /// <summary>Why it cannot be turned on now; null when it can.</summary>
    public string Refusal { get; set; }
}

public static class ServerHttpsStates
{
    public const string Off = "off";
    public const string Starting = "starting";
    public const string On = "on";
    public const string Stopping = "stopping";
    public const string Failed = "failed";
}

/// <summary>Why https could not be turned on or off, or what is wrong with it while it is on. In each case the apps go on as before.</summary>
public static class ServerHttpsProblems
{
    public const string NoDocker = "no_docker";
    public const string ImageUnavailable = "image_unavailable";

    /// <summary>The detail is the port and, when it can be told, the program.</summary>
    public const string PortTaken = "port_taken";

    /// <summary>There are containers, networks or volumes of these names which this server entry did not make; the detail lists them, "kind name" each.</summary>
    public const string NotOurs = "not_ours";

    /// <summary>The name does not lead anywhere.</summary>
    public const string NameNotFound = "name_not_found";

    /// <summary>The name leads somewhere, and the certificate service did not find this server there.</summary>
    public const string NotReachable = "not_reachable";

    /// <summary>The domain says that others issue its certificates.</summary>
    public const string NotAllowedByDomain = "not_allowed_by_domain";

    public const string LimitReached = "limit_reached";
    public const string NoCertificate = "no_certificate";
    public const string ServerDidNotAnswer = "server_did_not_answer";

    /// <summary>It was on, and its web server is not there any more, or does not run.</summary>
    public const string WebServerGone = "web_server_gone";
    public const string WebServerStopped = "web_server_stopped";

    /// <summary>Https is on as before, and the newer web server did not start.</summary>
    public const string WebServerNotRenewed = "web_server_not_renewed";

    public const string Interrupted = "interrupted";
    public const string Unknown = "unknown";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { NoDocker, ImageUnavailable, PortTaken, NotOurs, NameNotFound, NotReachable, NotAllowedByDomain, LimitReached, NoCertificate, ServerDidNotAnswer, WebServerGone, WebServerStopped, WebServerNotRenewed, Interrupted, Unknown };

    /// <summary>What the look at a server with https finds when none of its apps can have their https address.</summary>
    public static readonly IReadOnlySet<string> OfTheWebServer = new HashSet<string>(StringComparer.Ordinal) { WebServerGone, WebServerStopped, PortTaken, NotOurs, NoDocker };
}
