using System.Text.Json.Serialization;
using Squid.Message.Enums;

namespace Squid.Message.Models.Publishing;

/// <summary>
/// One of the programs a project runs as, when it has several: a web server and a worker, say. It is a suggestion read from the project's files, or what its author wrote in <c>squid.yaml</c>. Whether Squid can publish it is for the recipe to say.
/// </summary>
public class PackagePart
{
    public const int MaxNameLength = 30;

    /// <summary>Unique in the project: lower case letters, digits and dashes, a letter first, at most <see cref="MaxNameLength"/> long.</summary>
    public string Name { get; set; }

    /// <summary>The Dockerfile it is built with, relative to the project; null when the project names none that is there.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Dockerfile { get; set; }

    /// <summary>The folder it is built from, relative to the project (<c>.</c> for the whole of it); null when the project does not say.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Folder { get; set; }

    /// <summary>The stage of the Dockerfile that is run, when it is not the last one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Stage { get; set; }

    /// <summary>What it is started with instead of the image's own command, in one line as for a shell.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Command { get; set; }

    /// <summary>The project gives a command that is not told here, because it may hold a secret or cannot be written in one line. Without it this part is not complete.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CommandLeftOut { get; set; }

    /// <summary>The port it listens on.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Port { get; set; }

    /// <summary>Whether the project opens it to the outside; null when it does not say. For a person to decide, never to be taken as decided.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Public { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string HealthPath { get; set; }

    /// <summary>Only the variables by which it differs from the other parts. As everywhere, the value of a secret is never kept.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PackageVariable> Variables { get; set; }

    public PackageFindingSource Source { get; set; }

    public FindingConfidence Confidence { get; set; }

    /// <summary>
    /// Something only a person can give is missing: its command was left out, or the Dockerfile the Compose file names is not there. A part whose files name no Dockerfile at all, as a process of a <c>Procfile</c>, does not need
    /// a person for that: whether Squid can build it without one is for the recipe to say.
    /// </summary>
    public bool NeedsPerson { get; set; }
}
