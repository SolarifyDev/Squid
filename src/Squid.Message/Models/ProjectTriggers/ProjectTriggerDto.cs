using System.Text.Json;

namespace Squid.Message.Models.ProjectTriggers;

public sealed class ProjectTriggerDto : ProjectTriggerSummaryDto
{
    /// <summary>Present when the installed handler recognizes and validates the stored configuration.</summary>
    public JsonElement? Configuration { get; set; }

    /// <summary>The most recent Release this trigger created, independent of how many recent runs were skipped or failed.</summary>
    public int? LastReleaseId { get; set; }

    public string LastReleaseVersion { get; set; }

    public DateTimeOffset? LastReleaseCreatedAt { get; set; }
}
