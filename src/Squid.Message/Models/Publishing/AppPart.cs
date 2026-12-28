using System.Text.Json.Serialization;
using Squid.Message.Attributes;

namespace Squid.Message.Models.Publishing;

/// <summary>
/// One of the programs an app runs as, when it has several: a web server and a worker, say. This is what a person decided; what a project suggests is a <see cref="PackagePart"/>. All parts are published together, as one version. Which of the
/// settings a part needs is for the recipe to say: one that builds it needs to know from what.
/// </summary>
public record AppPart
{
    [RequiredField]
    [FieldHelp("The part's name, unique in the app: lower case letters, digits and dashes, a letter first. The other parts reach it by this name.")]
    public string Name { get; set; }

    [FieldHelp("The Dockerfile it is built with, relative to the project.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Dockerfile { get; set; }

    [FieldHelp("The folder it is built from, relative to the project; the whole project when left out.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Folder { get; set; }

    [FieldHelp("The stage of the Dockerfile to run, when it is not the last one.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Stage { get; set; }

    [FieldHelp("What it is started with instead of the image's own command, in one line. Never write a secret here: use a variable.")]
    [NotLogged]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Command { get; set; }

    [FieldHelp("The port it listens on inside its container.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Port { get; set; }

    [FieldHelp("Whether people open this part: it gets the app's address. Exactly one part is public; the others are reached only by the parts of the app.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Public { get; set; }

    [FieldHelp("The page of the public part that is checked before a new version replaces the running one, such as /healthz.")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string HealthPath { get; set; }
}

/// <summary>What a publish does to one of the app's parts.</summary>
public class PublishPreviewPartDto
{
    public string Name { get; set; }

    public AppPartChange Change { get; set; }

    /// <summary>The part as this publish makes it; left out for one that goes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppPart Now { get; set; }

    /// <summary>The part as the app has it; left out for a new one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppPart Before { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppPartChange
{
    Keep = 1,
    Add = 2,
    Change = 3,
    Remove = 4
}
