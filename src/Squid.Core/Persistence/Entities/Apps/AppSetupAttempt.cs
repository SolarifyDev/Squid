namespace Squid.Core.Persistence.Entities.Apps;

/// <summary>One publish of a setup run. Resuming the step that makes it adds no second one.</summary>
public class AppSetupAttempt : IEntity
{
    public int RunId { get; set; }

    public int Number { get; set; }

    // What Squid itself changed for this publish; null for the first.
    public string Changed { get; set; }
    public string ChangedFrom { get; set; }
    public string ChangedTo { get; set; }

    public int? DeploymentId { get; set; }

    public int? TaskId { get; set; }

    public string ResultCode { get; set; }

    public string ResultDetail { get; set; }

    public DateTimeOffset StartedDate { get; set; }

    public DateTimeOffset? FinishedDate { get; set; }
}
