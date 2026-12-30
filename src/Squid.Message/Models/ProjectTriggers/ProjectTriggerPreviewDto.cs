using System.Text.Json.Serialization;

namespace Squid.Message.Models.ProjectTriggers;

public sealed record ProjectTriggerPreviewEnvironmentDto(int Id, string Name);

public sealed record ProjectTriggerPreviewChangeDto(string Field, string Before, string After);

public sealed class ProjectTriggerPreviewDto
{
    public string Operation { get; init; }

    public int ProjectId { get; init; }

    public string ProjectName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TriggerId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Revision { get; init; }

    public string Name { get; init; }

    public string TriggerType { get; init; }

    public string ActionType { get; init; }

    public bool IsDisabled { get; init; }

    public bool AlreadyInTargetState { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ChannelId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string ChannelName { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SourceEnvironmentId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string SourceEnvironmentName { get; init; }

    public List<ProjectTriggerPreviewEnvironmentDto> DestinationEnvironments { get; init; } = [];

    public bool AllDestinationEnvironments { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string TimeZoneId { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string ScheduleSummary { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? NextDueAt { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string EventType { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> EventCategories { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Tags { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ShouldRedeploy { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ProjectTriggerPreviewChangeDto> Changes { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> ExtraDetails { get; init; }

    [JsonIgnore]
    public string StateStamp { get; set; }
}
