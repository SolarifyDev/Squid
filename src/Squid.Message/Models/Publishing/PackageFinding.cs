using Squid.Message.Enums;

namespace Squid.Message.Models.Publishing;

/// <summary>What every finding carries besides its subject: the value, where it was read, how sure it is, and whether a person has to supply or decide something.</summary>
public abstract class PackageEvidence
{
    public string Value { get; set; }

    public PackageFindingSource Source { get; set; }

    public FindingConfidence Confidence { get; set; }

    public bool NeedsPerson { get; set; }
}

public class PackageFinding : PackageEvidence
{
    public string Key { get; set; }
}

/// <summary>One environment variable the project says it reads. <see cref="PackageEvidence.Value"/> is a default worth using, and null when there is none: a placeholder is not a default, and the value of a secret is never kept.</summary>
public class PackageVariable : PackageEvidence
{
    public string Name { get; set; }

    public PackageVariableKind Kind { get; set; }

    /// <summary>The value has to be stored encrypted and never shown.</summary>
    public bool Secret { get; set; }

    /// <summary>The value is built into the files the browser gets, so it has to be known when the app is built, and everybody can read it.</summary>
    public bool BuildTime { get; set; }

    /// <summary>The example names localhost, which inside a container is the container itself.</summary>
    public bool NamesLocalhost { get; set; }
}

/// <summary>A file of the package, relative to its effective root, and the line (from 1) when the finding is about one.</summary>
public class PackageFindingSource
{
    public string File { get; set; }

    public int? Line { get; set; }
}

/// <summary>The keys of <see cref="PackageFinding.Key"/>. Stored with every pushed package, so a value here is never renamed.</summary>
public static class PackageFindingKeys
{
    /// <summary>The package carries a real environment file. Only its path is a fact: what it holds is never one. The upload looks through those a build reads for values that would become public, and keeps no value.</summary>
    public const string EnvironmentFile = "env.file";

    /// <summary>The project names more variables than are kept; the value is how many are.</summary>
    public const string VariablesTruncated = "env.truncated";

    /// <summary>A quoted value of an example file runs over several lines, so variables named in them were not read; the value is how many lines. The source is where the quote opens.</summary>
    public const string VariableLinesSkipped = "env.lines-skipped";

    /// <summary>A service of the Compose file takes variables from another place (an alias, or an <c>env_file</c>), and those were not read. The value is the file, when it names one.</summary>
    public const string VariablesElsewhere = "env.elsewhere";

    /// <summary>Project files such as <c>*.csproj</c> that were not read, because there are too many or they are too big, so what they say is missing here; the value is how many. The source is the first of them.</summary>
    public const string FilesNotRead = "files.not-read";

    /// <summary>A language the project is written in, such as <c>node</c>. Its version, when a file says one, is under <see cref="LanguageVersion"/>.</summary>
    public const string Language = "language";

    /// <summary>What installs the project's packages, told from its lock file.</summary>
    public const string PackageManager = "package-manager";

    /// <summary>A framework the project uses. When there are several, the first is the one that decides how the app runs.</summary>
    public const string Framework = "framework";

    /// <summary>A database or other service the project has a library for. Somebody has to say where it is.</summary>
    public const string Service = "service";

    /// <summary>What changes the structure of the project's database. Never run without a person's yes.</summary>
    public const string Migrations = "migrations";

    /// <summary>A service of the Compose file that is built from the package. More than one means the project has several apps.</summary>
    public const string ComposeBuild = "compose.build";

    /// <summary>A database or other known service the Compose file runs beside the app.</summary>
    public const string ComposeService = "compose.service";

    /// <summary>The Compose file could not be read to its end.</summary>
    public const string ComposeBroken = "compose.broken";

    /// <summary>A Dockerfile that is not at the root of the package.</summary>
    public const string Dockerfile = "dockerfile";

    /// <summary>A Dockerfile with a name of its own, such as <c>WebApiDockerfile</c> or <c>Dockerfile.worker</c>, wherever it is. It is not used unless somebody names it.</summary>
    public const string DockerfileNamed = "dockerfile.named";

    /// <summary>A Dockerfile that is not offered as a part, because it looks like it only makes an image that others start from. A guess: somebody may still choose it. The source is the line that uses it, when there is one.</summary>
    public const string DockerfileBase = "dockerfile.base";

    /// <summary>An image that one of the project's own Dockerfiles seems to make and another starts from; the value is its name. Building the other works only where that image can be pulled.</summary>
    public const string BaseImage = "dockerfile.base-image";

    /// <summary>The project has more parts than are kept; the value is how many it has.</summary>
    public const string PartsTruncated = "parts.truncated";

    /// <summary>The project has no lock file, so a later build can get newer versions of its packages. The value is the language.</summary>
    public const string NoLockFile = "build.no-lock-file";

    /// <summary>The project's packages come from a registry that wants a password; the value is its host. A build has no password to give it. With <c>NeedsPerson</c> false it is a public registry, which works without the password for public packages.</summary>
    public const string PrivateRegistry = "build.private-registry";

    /// <summary>The project has a <c>.dockerignore</c> and no Dockerfile. A build by Squid does not use it, so what it leaves out becomes part of the app's image.</summary>
    public const string IgnoreFileNotUsed = "build.ignore-file-not-used";

    /// <summary>How a Node project starts: a script of its package.json (<c>start:prod</c>, <c>start</c>) or a file (<c>server.js</c>, <c>index.js</c>, <c>app.js</c>).</summary>
    public const string NodeStart = "node.start";

    /// <summary>A folder with an app of its own. Somebody has to choose when there are several, the one at the root included. One that is only told from a file such as <c>index.js</c> has medium confidence, is more often a library, and does not count.</summary>
    public const string App = "app";

    /// <summary>A Git submodule whose files are not in the package; the value is its folder.</summary>
    public const string SubmoduleMissing = "submodule.missing";

    /// <summary>The app writes files while it runs, and they go with its container. The value is the folder, when it is known: an absolute path in the container, or one relative to the project. A <see cref="Service"/> of <c>sqlite</c> says the same without a folder.</summary>
    public const string WritesFiles = "files.written";

    /// <summary>The command that starts one of the project's processes, by the process' name in the Procfile.</summary>
    public static string Process(string name) => "process." + name;

    /// <summary>The version of a language the project wants, as its file writes it: a version or a range.</summary>
    public static string LanguageVersion(string language) => "language." + language + ".version";
}
