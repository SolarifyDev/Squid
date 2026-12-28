namespace Squid.Message.Models.Publishing;

/// <summary>How Squid builds a project that has no Dockerfile, for a person to read before anything is built.</summary>
public sealed class BuildDescription
{
    /// <summary>What comes out of the build: see <see cref="BuildDescriptionKinds"/>. Others may be added.</summary>
    public string Kind { get; set; }

    /// <summary>The Dockerfile Squid writes for the project, as it is used.</summary>
    public string Dockerfile { get; set; }

    public List<BuildChoice> Choices { get; set; } = new();
}

public static class BuildDescriptionKinds
{
    /// <summary>An app that runs with Node.</summary>
    public const string Node = "node";

    /// <summary>A folder of files, shown by a web server.</summary>
    public const string Static = "static";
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
}

public static class BuildChoiceNames
{
    /// <summary>The major version of Node.</summary>
    public const string Node = "node";

    public const string PackageManager = "package-manager";

    /// <summary>The script or file the app is started with. A site has none.</summary>
    public const string Start = "start";
}
