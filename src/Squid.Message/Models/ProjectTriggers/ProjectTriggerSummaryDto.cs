namespace Squid.Message.Models.ProjectTriggers;

public class ProjectTriggerSummaryDto
{
    public int Id { get; set; }

    public int SpaceId { get; set; }

    public int ProjectId { get; set; }

    public string Name { get; set; }

    public string Description { get; set; }

    public string TriggerType { get; set; }

    public string ActionType { get; set; }

    public bool IsAvailable { get; set; }

    public bool IsDisabled { get; set; }

    /// <summary>The Channel of an External Feed trigger, read from its stored configuration.</summary>
    public int? ChannelId { get; set; }

    /// <summary>The Channel name when the referenced Channel still exists in the project's space.</summary>
    public string ChannelName { get; set; }

    /// <summary>Read-only source summary for External Feed triggers; the full configuration stays on the detail endpoint.</summary>
    public List<ProjectTriggerSourceSummaryDto> Sources { get; set; }

    /// <summary>Why this trigger cannot be used as stored: its type/action is unsupported or its configuration is unreadable.</summary>
    public string UnavailableReason { get; set; }

    public int Revision { get; set; }

    public int ExecutionUserId { get; set; }

    public DateTimeOffset? LastCheckedAt { get; set; }

    public string LastOutcome { get; set; }

    public DateTimeOffset? NextDueAt { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public int CreatedBy { get; set; }

    public DateTimeOffset LastModifiedDate { get; set; }

    public int LastModifiedBy { get; set; }
}

public sealed class ProjectTriggerSourceSummaryDto
{
    public string ActionName { get; set; }

    /// <summary>May be empty for an unnamed Kubernetes container binding.</summary>
    public string PackageReferenceName { get; set; }
}
