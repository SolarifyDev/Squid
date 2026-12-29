namespace Squid.Core.Persistence.Entities.Deployments;

/// <summary>That a server gives its apps an https address, by a web server Squid runs there.</summary>
public class ServerHttps : IEntity<int>
{
    public int Id { get; set; }

    public int SpaceId { get; set; }
    public int MachineId { get; set; }

    /// <summary>Every name under it leads to this server.</summary>
    public string BaseDomain { get; set; }

    /// <summary>One of <see cref="Squid.Message.Models.Machines.ServerHttpsStates"/>, never "off": then there is no row.</summary>
    public string State { get; set; }

    public string ResultCode { get; set; }
    public string ResultDetail { get; set; }

    /// <summary>Goes up with everything a person asks for, so what an earlier request ended with is not taken for the answer to this one.</summary>
    public int Attempt { get; set; }

    /// <summary>What the last look found wrong with the web server while it is on: one of <see cref="Squid.Message.Models.Machines.ServerHttpsProblems.OfTheWebServer"/>.</summary>
    public string WebServerCode { get; set; }
    public string WebServerDetail { get; set; }

    /// <summary>The image its web server runs, as the server last said.</summary>
    public string WebServerImage { get; set; }

    /// <summary>When the server last said how its web server is.</summary>
    public DateTimeOffset? CheckedDate { get; set; }

    public int ChangedBy { get; set; }
    public DateTimeOffset ChangedDate { get; set; }

    /// <summary>When the web server is next told which name leads to which app. Null: now.</summary>
    public DateTimeOffset? AppsDueDate { get; set; }

    /// <summary>Goes up with every change to those names, so the server can tell an older list from a newer one.</summary>
    public long AppsRevision { get; set; }
}
