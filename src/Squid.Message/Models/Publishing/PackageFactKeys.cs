namespace Squid.Message.Models.Publishing;

/// <summary>The keys of <see cref="PackageFacts.Values"/>. Stored with every pushed package, so a value here is never renamed.</summary>
public static class PackageFactKeys
{
    public const string True = "true";

    // Archive shape
    public const string ArchiveWrapped = "archive.wrapped";
    public const string ArchiveRoot = "archive.root";
    public const string FilesCount = "files.count";
    public const string FilesTruncated = "files.truncated";
    public const string FactsTruncated = "facts.truncated";
    public const string FilesOversized = "files.oversized";

    // File markers (relative to the effective root)
    public const string MarkerDockerfile = "marker.dockerfile";
    public const string MarkerCompose = "marker.compose";
    public const string MarkerIndexHtml = "marker.index-html";
    public const string MarkerIndexHtmlDir = "marker.index-html.dir";
    /// <summary>A build output folder with an index.html of its own, when <see cref="MarkerIndexHtmlDir"/> names another one: the first is what a build made of the second.</summary>
    public const string MarkerIndexHtmlBuiltDir = "marker.index-html.built-dir";
    public const string MarkerSquidYaml = "marker.squid-yaml";

    // Dockerfile
    public const string DockerfileExposePort = "dockerfile.expose.port";

    /// <summary>The project's files name the variable PORT, so it expects to be told where to listen. Absent when they do not, and from a package pushed before this was recorded.</summary>
    public const string PortNamed = "port.named";

    // Node
    public const string NodePackageJson = "node.package-json";
    public const string NodeBuildScript = "node.build-script";
    public const string NodeStartScript = "node.start-script";
    public const string NodeEngines = "node.engines";
    public const string NodeError = "node.error";
    /// <summary>What installs the project's packages: npm, pnpm, yarn or bun. Absent from a package pushed before this was recorded, as is <see cref="NodeLockFile"/>.</summary>
    public const string NodePackageManager = "node.package-manager";
    /// <summary>The lock file of <see cref="NodePackageManager"/>, or <c>none</c>.</summary>
    public const string NodeLockFile = "node.lock-file";
    /// <summary>The number the format of the lock file of pnpm or yarn has, such as 9; 1 is yarn 1. Each version of them reads only the formats of its time. Absent when it is not known.</summary>
    public const string NodeLockFileVersion = "node.lock-file.version";
    /// <summary>The project says which version of <see cref="NodePackageManager"/> it wants: package.json names it, or it brings its own yarn. It is then installed with that version.</summary>
    public const string NodePackageManagerNamed = "node.package-manager.named";
    /// <summary>The start script runs a program of the development packages, or another script that may, so an image without them would not start.</summary>
    public const string NodeStartNeedsDevelopmentPackages = "node.start.needs-development-packages";
    /// <summary>The start script, or one it runs, calls bun. An app Squid builds runs with Node, in an image without bun.</summary>
    public const string NodeStartRunsBun = "node.start.runs-bun";

    // Python
    /// <summary>What installs the project's packages: pip, uv, poetry, pdm, pipenv, or <c>none</c> when nothing names them. Absent for a project in another language, and from a package pushed before this was recorded.</summary>
    public const string PythonInstaller = "python.installer";
    /// <summary>The file <see cref="PythonInstaller"/> reads the packages from.</summary>
    public const string PythonInstallerFile = "python.installer.file";
    /// <summary>How the app starts: procfile, django, fastapi, flask or streamlit. Absent when Squid does not know.</summary>
    public const string PythonStart = "python.start";
    /// <summary>The file the app is in, one of a fixed list.</summary>
    public const string PythonStartFile = "python.start.file";
    /// <summary>The name the app has in that file, one of a fixed list.</summary>
    public const string PythonStartName = "python.start.name";
    /// <summary>The project lists the web server its framework is started with.</summary>
    public const string PythonServerListed = "python.server-listed";

    // .NET
    /// <summary>How many web projects there are, tests not counted. Absent for a project in another language, and from a package pushed before this was recorded.</summary>
    public const string DotNetWebProjects = "dotnet.web-projects";
    /// <summary>The web project's file, or the first ones when there are several, separated by a comma.</summary>
    public const string DotNetProject = "dotnet.project";
    /// <summary>The versions the web project can be built for, separated by a space, such as <c>8.0 9.0</c>. Absent when Squid can build for none of them.</summary>
    public const string DotNetTargets = "dotnet.targets";
    /// <summary>What the web project names as its target, as it writes it. Absent when that was not found.</summary>
    public const string DotNetTargetsAsked = "dotnet.targets.asked";
    /// <summary>The file that names the target.</summary>
    public const string DotNetTargetsFile = "dotnet.targets.file";
    /// <summary>The newest version any project beside it is built for, which the tools have to know.</summary>
    public const string DotNetSdk = "dotnet.sdk";
    /// <summary>The web project builds a part of itself with Node.</summary>
    public const string DotNetNeedsNode = "dotnet.needs-node";

    // squid.yaml
    public const string SquidRecipe = "squid.recipe";
    public const string SquidRunPort = "squid.run.port";
    public const string SquidRunCommand = "squid.run.command";
    public const string SquidHealthPath = "squid.health.path";
    public const string SquidError = "squid.error";
    /// <summary>What is wrong with <c>parts</c> in squid.yaml. No parts are suggested then: what the author meant is not guessed.</summary>
    public const string SquidPartsError = "squid.parts.error";

    // An inspector that threw: this prefix followed by the inspector's type name, valued with the error message.
    public const string InspectorFailedPrefix = "inspector.failed.";

    /// <summary>The PreDeploy and PostDeploy scripts at the top of the package, separated by ", ", or <see cref="NoPackageScripts"/>. Absent for a version stored before Squid looked for them.</summary>
    public const string PackageScripts = "package.scripts";
    public const string NoPackageScripts = "none";
}
