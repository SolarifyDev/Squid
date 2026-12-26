using System.Text.Json.Serialization;

namespace Squid.Message.Models.ProjectTriggers;

public sealed class DeploymentTargetTriggerConfiguration
{
    public const string MachineBecameAvailable = "MachineBecameAvailable";
    public const string MachineEnabled = "MachineEnabled";
    public const string MachineFoundHealthy = "MachineFoundHealthy";
    public const string MachineFoundWithWarnings = "MachineFoundWithWarnings";
    public const string MachineCreated = "MachineCreated";
    public const string MachineDeploymentRelatedPropertyModified = "MachineDeploymentRelatedPropertyModified";
    public const string MachineDisabled = "MachineDisabled";
    public const string MachineFoundUnavailable = "MachineFoundUnavailable";

    public static readonly IReadOnlyList<string> DefaultEventCategories =
    [
        MachineEnabled,
        MachineFoundHealthy,
        MachineFoundWithWarnings
    ];

    public static readonly IReadOnlyList<string> AllEventCategories =
    [
        MachineEnabled,
        MachineFoundHealthy,
        MachineFoundWithWarnings,
        MachineCreated,
        MachineDeploymentRelatedPropertyModified,
        MachineDisabled,
        MachineFoundUnavailable
    ];

    [JsonPropertyName("schemaVersion")]
    public int SchemaVersion { get; init; }
    [JsonPropertyName("eventType")]
    public string EventType { get; init; } = MachineBecameAvailable;
    [JsonPropertyName("eventCategories")]
    public string[] EventCategories { get; init; } = [];
    [JsonPropertyName("environmentIds")]
    public int[] EnvironmentIds { get; init; } = [];
    [JsonPropertyName("tags")]
    public string[] Tags { get; init; } = [];
    [JsonPropertyName("shouldRedeploy")]
    public bool ShouldRedeploy { get; init; }
}
