using System.Text.Json.Serialization;

namespace Squid.Message.Models.ProjectTriggers;

public sealed class ScheduledDeploymentTriggerConfiguration
{
    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; }
    public int? ChannelId { get; init; }
    public int? SourceEnvironmentId { get; init; }
    public int DestinationEnvironmentId { get; init; }
    public bool? ShouldRedeploy { get; init; }
    public bool? UseDefaultReleaseVersioning { get; init; }
    public string TimeZoneId { get; init; }
    public DeploymentTriggerSchedule Schedule { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(DailyDeploymentSchedule), "Daily")]
[JsonDerivedType(typeof(MonthlyDeploymentSchedule), "DaysPerMonth")]
[JsonDerivedType(typeof(CronDeploymentSchedule), "CronExpression")]
public abstract class DeploymentTriggerSchedule { }

public sealed class DailyDeploymentSchedule : DeploymentTriggerSchedule
{
    public DayOfWeek[] DaysOfWeek { get; init; }
    public string Interval { get; init; }
    public int? Every { get; init; }
    public string StartTime { get; init; }
    public string RunAfter { get; init; }
    public string RunUntil { get; init; }
}

public sealed class MonthlyDeploymentSchedule : DeploymentTriggerSchedule
{
    public string On { get; init; }
    public string Date { get; init; }
    public string DayOfWeekOrdinal { get; init; }
    public DayOfWeek? DayOfWeek { get; init; }
    public string StartTime { get; init; }
}

public sealed class CronDeploymentSchedule : DeploymentTriggerSchedule
{
    public string Expression { get; init; }
}
