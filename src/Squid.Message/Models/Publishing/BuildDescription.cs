using System.Text.Json.Serialization;
using Squid.Message.Attributes;

namespace Squid.Message.Models.Publishing;

/// <summary>How Squid builds a project that has no Dockerfile, for a person to read before anything is built.</summary>
public sealed class BuildDescription
{
    /// <summary>What comes out of the build: see <see cref="BuildDescriptionKinds"/>. Others may be added.</summary>
    public string Kind { get; set; }

    /// <summary>The Dockerfile Squid writes for the project, as it is used, or the one the app was given.</summary>
    [NotLogged(WithSha256 = true)]
    public string Dockerfile { get; set; }

    /// <summary>Of <see cref="Dockerfile"/>, when the app was given it; left out for one Squid writes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string DockerfileSha256 { get; set; }

    /// <summary>The project brings a Dockerfile of its own, so that one is built, and <see cref="Dockerfile"/>, which the app was given, is only kept. Left out when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UsesOwnDockerfile { get; set; }

    /// <summary>The Dockerfile the app was given says nowhere how the app starts, so the image it starts from decides that. Left out when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StartsAsItsImageDoes { get; set; }

    public List<BuildChoice> Choices { get; set; } = new();

    /// <summary>The project brings a Dockerfile of its own, and it is not used: the app was made by Squid before, or the build recipe is named. <c>recipe: dockerfile</c> in <c>squid.yaml</c> changes to it. Left out when false.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LeavesOwnDockerfile { get; set; }

    /// <summary>The values of the project's environment files that the build puts into files everybody can read.</summary>
    public List<BuildPublicValue> PublicValues { get; set; } = new();
}

/// <summary>A value a build makes public, by its name and file. What it is, is never said.</summary>
public sealed class BuildPublicValue
{
    public string Name { get; set; }

    /// <summary>Relative to the package.</summary>
    public string File { get; set; }

    /// <summary>The version is published only after a person confirmed it by name.</summary>
    public bool LooksPrivate { get; set; }

    /// <summary>A person has confirmed the value it has now. False for one that does not look private.</summary>
    public bool Confirmed { get; set; }

    public static string DecisionOf(string name) => $"Confirm that {name} may be public although it looks private: everybody who opens the app can read its value";
}

public static class BuildDescriptionKinds
{
    /// <summary>An app that runs with Node.</summary>
    public const string Node = "node";

    /// <summary>An app that runs with Python.</summary>
    public const string Python = "python";

    /// <summary>An app that runs with .NET.</summary>
    public const string DotNet = "dotnet";

    /// <summary>A folder of files, shown by a web server.</summary>
    public const string Static = "static";

    /// <summary>Whatever the Dockerfile the app was given makes.</summary>
    public const string Dockerfile = "dockerfile";
}

/// <summary>One thing Squid decided about how a project is built, and what in the project made it decide so.</summary>
public sealed class BuildChoice
{
    /// <summary>What was decided: see <see cref="BuildChoiceNames"/>. Others may be added.</summary>
    public string Name { get; set; }

    public string Value { get; set; }

    /// <summary>What the project asks for, as it writes it, when Squid does something else; null otherwise.</summary>
    public string Asked { get; set; }

    /// <summary>Null when nothing in the project says it and Squid chose its default.</summary>
    public PackageFindingSource Source { get; set; }

    /// <summary>The day (<c>yyyy-MM-dd</c>) from which its maker repairs no security faults of this version any more. Left out while it does.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string SupportEnded { get; set; }
}

public static class BuildChoiceNames
{
    /// <summary>The major version of Node.</summary>
    public const string Node = "node";

    /// <summary>The version of Python, such as 3.12.</summary>
    public const string Python = "python";

    /// <summary>The version of .NET, such as 10.0.</summary>
    public const string DotNet = "dotnet";

    public const string PackageManager = "package-manager";

    /// <summary>The web server Squid adds because the project lists none, with its version.</summary>
    public const string AddedServer = "added-server";

    /// <summary>The script or file the app is started with. A site has none.</summary>
    public const string Start = "start";
}
