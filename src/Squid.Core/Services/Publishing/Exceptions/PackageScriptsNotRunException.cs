namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>The package has scripts an app never runs, and nobody said yet that it may be published without them. Nothing was changed.</summary>
public sealed class PackageScriptsNotRunException(IReadOnlyList<string> files) : InvalidOperationException($"The package has scripts that an app does not run on the server: {string.Join(", ", files)}. Publish it without them, or deploy the package with a project of your own, whose \"Deploy a Package\" step runs them.")
{
    public const string ErrorKind = "package_scripts_not_run";

    /// <summary>The field of the request that agrees to it; the files are given under it.</summary>
    public const string Field = "withoutPackageScripts";

    public IReadOnlyList<string> Files { get; } = files;

    public string FileNames => string.Join(", ", Files);
}
