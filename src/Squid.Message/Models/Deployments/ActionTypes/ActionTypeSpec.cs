using System.Text.Json.Serialization;
using Squid.Message.Enums.Deployments;

namespace Squid.Message.Models.Deployments.ActionTypes;

/// <summary>
/// What one action type is, where it runs and which properties it reads. Declared once next to the type's handler; the backend's
/// behaviour is the truth for every default and allowed value.
/// </summary>
public record ActionTypeSpec
{
    public string Type { get; init; }

    /// <summary>Other names clients saved this type under; a step saved under one is stored as <see cref="Type"/>. Null when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string> Aliases { get; init; }

    public string DisplayName { get; init; }

    /// <summary>One line, at most 120 characters.</summary>
    public string Summary { get; init; }

    public ActionTypeCategory Category { get; init; }

    public ActionTypeScope Scope { get; init; }

    /// <summary>The target kinds whose transport accepts this type. Empty for a step-level type that runs only on the server.</summary>
    public IReadOnlyList<ActionTargetKind> TargetKinds { get; init; } = [];

    public ActionRunsOn RunsOn { get; init; }

    public ActionPackageModel Package { get; init; }

    public IReadOnlyList<PropertySpec> Properties { get; init; } = [];

    /// <summary>
    /// The settings every step has whatever its type (target tags, run on the server, condition, start trigger, environments …), each with its
    /// <see cref="PropertySpec.Location"/>: the same list for every type, answered when one type is described; null in the catalog itself.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<PropertySpec> CommonProperties { get; init; }

    /// <summary>The action properties of a minimal valid step of this type.</summary>
    public IReadOnlyDictionary<string, string> Example { get; init; } = new Dictionary<string, string>();

    public ActionTypeStatus Status { get; init; }
}
