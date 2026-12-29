using System.Text.Json.Serialization;
using Squid.Message.Attributes;

namespace Squid.Message.Models.Apps;

/// <summary>The variables a published app runs with in the environment it is published to.</summary>
public class AppVariablesDto
{
    /// <summary>Whether the caller may give, change or take away one with a publish.</summary>
    public bool CanEdit { get; set; }

    /// <summary>By name; one for a part of the app comes after those for all of it.</summary>
    public IReadOnlyList<AppVariableDto> Items { get; set; } = [];
}

public class AppVariableDto
{
    public string Name { get; set; }

    /// <summary>The part of the app it is for; left out when it is for the whole app.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Part { get; set; }

    /// <summary>Null for a secret, which is never shown again.</summary>
    [SecretWhen(nameof(IsSensitive))]
    public string Value { get; set; }

    public bool IsSensitive { get; set; }

    /// <summary>Somebody made it on the project's Variables page for more or less than this environment. Publishing neither changes it nor takes it away.</summary>
    public bool IsFromVariablesPage { get; set; }

    /// <summary>
    /// Whether the version that is online has it as it is now. Null when that cannot be told: a secret was saved again since, and nobody is told whether it is still the same, because that would confirm a guess.
    /// </summary>
    public bool? InUse { get; set; }
}
