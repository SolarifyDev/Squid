using System.IO.Compression;
using Squid.Core.Services.DeploymentExecution.Exceptions;

namespace Squid.Core.Services.DeploymentExecution.Script;

/// <summary>Reads a script file out of a package (a zip archive) that the release already acquired.</summary>
public interface IPackageScriptSourceReader : IScopedDependency
{
    /// <summary>Returns the text of <paramref name="scriptFileName"/> inside the package at <paramref name="packageFilePath"/>.</summary>
    string Read(string packageFilePath, string scriptFileName);
}

public sealed class PackageScriptSourceReader : IPackageScriptSourceReader
{
    public string Read(string packageFilePath, string scriptFileName)
    {
        if (string.IsNullOrWhiteSpace(packageFilePath) || !File.Exists(packageFilePath))
            throw new DeploymentValidationException("The script package was not acquired before the step ran.");

        var path = NormalizePath(scriptFileName);
        if (string.IsNullOrEmpty(path))
            throw new DeploymentValidationException("A package-sourced Run Script needs the path of the script file inside the package.");

        using var archive = ZipFile.OpenRead(packageFilePath);
        var entry = archive.Entries.FirstOrDefault(e => string.Equals(NormalizePath(e.FullName), path, StringComparison.OrdinalIgnoreCase));

        if (entry == null)
            throw new DeploymentValidationException($"The script file '{scriptFileName}' was not found in the package '{Path.GetFileName(packageFilePath)}'.");

        using var reader = new StreamReader(entry.Open());
        return reader.ReadToEnd();
    }

    private static string NormalizePath(string path)
        => path?.Trim().Replace('\\', '/').TrimStart('/');
}
