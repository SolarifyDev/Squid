namespace Squid.Message.Models.Publishing;

/// <summary>
/// Everything that varies in a Dockerfile Squid writes for a Node project. Only enums and flags, on purpose: no text of a project can reach the Dockerfile, so no name, version or
/// script in it can change what is built beyond these choices.
/// </summary>
public sealed record BuildChoices
{
    public BuildKind Kind { get; init; }

    public NodeRelease Node { get; init; } = NodeRelease.Node24;

    /// <summary>The project asks for a Node version Squid does not build with. A build that fails then says which one it was built with.</summary>
    public bool NodeIsNotTheOneAsked { get; init; }

    public BuildPackageManager PackageManager { get; init; }

    public bool HasLockFile { get; init; }

    public bool HasBuildScript { get; init; }

    /// <summary>How the app is started. Not used for a site.</summary>
    public AppStart Start { get; init; }

    /// <summary>The start script runs a program of the development packages, such as tsx, so they stay in the image.</summary>
    public bool StartNeedsDevelopmentPackages { get; init; }
}

public enum BuildKind
{
    /// <summary>A program that keeps running and answers requests.</summary>
    App = 0,

    /// <summary>Files a build makes, served as they are.</summary>
    Site = 1
}

public enum NodeRelease
{
    Node22 = 22,
    Node24 = 24
}

public enum BuildPackageManager
{
    Npm = 0,
    Bun = 1,
    Pnpm = 2,

    /// <summary>Yarn 1, whose lock file and commands the later ones do not share.</summary>
    YarnClassic = 3,

    /// <summary>Yarn 2 and later.</summary>
    Yarn = 4
}

public enum AppStart
{
    StartScript = 0,
    StartProdScript = 1,
    ServerJs = 2,
    IndexJs = 3,
    AppJs = 4
}
