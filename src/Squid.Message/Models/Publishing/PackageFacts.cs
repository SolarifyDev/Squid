using System.Text.Json.Serialization;

namespace Squid.Message.Models.Publishing;

/// <summary>
/// What inspectors learned about a pushed package: a dictionary of typed facts (<see cref="PackageFactKeys"/>), and, when there are any, findings that say where they
/// come from. This is all that is stored with a version and served to recipes and clients; the archive's file list exists only while the push runs and is never part of it.
/// </summary>
public class PackageFacts
{
    public Dictionary<string, string> Values { get; set; } = new();

    /// <summary>What was found together with its source, how sure it is, and whether a person has to act on it (<see cref="PackageFindingKeys"/>). Null, and left out of the JSON, when there is nothing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PackageFinding> Findings { get; set; }

    /// <summary>The environment variables the project says it reads. Null, and left out of the JSON, when it names none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PackageVariable> Variables { get; set; }

    /// <summary>The programs the project runs as, when its files show several or its author lists them. Null, and left out of the JSON, for a project that is one app, and in a package pushed before this was recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PackagePart> Parts { get; set; }

    /// <summary>Every file of the project with "Dockerfile" in its name, relative to the project. Null, and left out of the JSON, when there is none or not all of them are known, and in a package pushed before this was recorded.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Dockerfiles { get; set; }
}
