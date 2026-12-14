using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squid.Message.Models.ProjectTriggers;

public enum ProjectTriggerFieldRequirement
{
    Optional = 0,
    Always = 1,
    When = 2,
    Forbidden = 3
}

public sealed record ProjectTriggerConfigFieldSpec
{
    public string Path { get; init; }

    public string Type { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public ProjectTriggerFieldRequirement Required { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string RequiredWhen { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Default { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string> AllowedValues { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string> Aliases { get; init; }

    public string Help { get; init; }
}

public sealed record ProjectTriggerConfigExampleDto(string Name, string Description, JsonElement? Configuration);

public sealed record ProjectTriggerTypeSpec
{
    public string TriggerType { get; init; }

    public string ActionType { get; init; }

    public string DisplayName { get; init; }

    public string Summary { get; init; }

    public int SchemaVersion { get; init; } = 1;

    public IReadOnlyList<string> RequiredPermissions { get; init; } = [];

    public IReadOnlyList<string> Constraints { get; init; } = [];

    public IReadOnlyList<ProjectTriggerConfigFieldSpec> Fields { get; init; } = [];

    public JsonElement? ConfigurationSchema { get; init; }

    public JsonElement? Example { get; init; }

    public IReadOnlyList<ProjectTriggerConfigExampleDto> Examples { get; init; } = [];
}
