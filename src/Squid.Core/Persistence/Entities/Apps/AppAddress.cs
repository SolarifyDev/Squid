namespace Squid.Core.Persistence.Entities.Apps;

/// <summary>The https name of an app in an environment, on the server it runs on.</summary>
public class AppAddress : IEntity<int>
{
    public int Id { get; set; }

    public int MachineId { get; set; }
    public int ProjectId { get; set; }
    public int EnvironmentId { get; set; }

    /// <summary>The container it leads to: only ever the app's own, by the name publishing gives its public part.</summary>
    public string Container { get; set; }

    /// <summary>The whole name, under the domain of the server. No two apps have the same.</summary>
    public string Host { get; set; }

    /// <summary>One of <see cref="Squid.Message.Models.Apps.AppHttpsStates"/>.</summary>
    public string State { get; set; }

    public string ProblemCode { get; set; }
}
