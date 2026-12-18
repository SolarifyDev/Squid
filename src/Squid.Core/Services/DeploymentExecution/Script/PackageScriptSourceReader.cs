using System.Formats.Tar;
using System.IO.Compression;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.Packages.BuiltIn;

namespace Squid.Core.Services.DeploymentExecution.Script;

/// <summary>Reads a script file from an acquired ZIP, TAR, or gzip-compressed TAR package.</summary>
public interface IPackageScriptSourceReader : IScopedDependency
{
    string Read(string packageFilePath, string scriptFileName);
}

public sealed class PackageScriptSourceReader : IPackageScriptSourceReader
{
    public string Read(string packageFilePath, string scriptFileName)
    {
        if (string.IsNullOrWhiteSpace(packageFilePath) || !File.Exists(packageFilePath))
            throw new DeploymentValidationException("The script package was not acquired before the step ran.");

        if (!TryNormalizeScriptPath(scriptFileName, out var path))
            throw new DeploymentValidationException("A package-sourced Run Script needs a relative script file path inside the package.");

        try
        {
            using var package = File.OpenRead(packageFilePath);
            var header = new byte[4];
            var count = package.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            package.Position = 0;
            var text = PackageArchiveSafety.IsZip(header[..count]) ? ReadZip(package, path) :
                ReadTar(package, path, PackageArchiveSafety.IsTarGz(header[..count]));

            return text ?? throw new DeploymentValidationException($"The script file '{scriptFileName}' was not found in the package '{Path.GetFileName(packageFilePath)}'.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new DeploymentValidationException("The acquired script package could not be read as a ZIP, TAR, or TAR.GZ archive.");
        }
    }

    internal static bool TryNormalizeScriptPath(string scriptFileName, out string path)
    {
        path = scriptFileName?.Trim().Replace('\\', '/');
        if (path?.StartsWith('/') == true) path = path[1..];
        path = PackageArchiveSafety.StripLeadingCurrentDirectory(path);

        return !string.IsNullOrWhiteSpace(path) && !path.EndsWith('/') && !path.Any(char.IsControl)
            && !PackageArchiveSafety.IsUnsafeArchiveEntry(path);
    }

    private static string ReadZip(Stream package, string path)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read);
        var matches = archive.Entries.Where(entry => entry.Name.Length > 0 && ((entry.ExternalAttributes >> 16) & 0xF000) is 0 or 0x8000
            && Matches(entry.FullName, path, StringComparison.OrdinalIgnoreCase)).ToList();
        var entry = matches.FirstOrDefault(candidate => Matches(candidate.FullName, path, StringComparison.Ordinal));

        if (entry == null && matches.Count > 1) throw AmbiguousPath(path);
        entry ??= matches.SingleOrDefault();
        if (entry == null) return null;

        using var content = entry.Open();
        return ReadScript(content, entry.Length);
    }

    private static string ReadTar(Stream package, string path, bool compressed)
    {
        var exact = ScanTar(package, path, compressed, StringComparison.Ordinal);
        if (exact != null) return exact;

        // A differently cased entry is safe to use only when no exact path exists and the match is unique.
        package.Position = 0;
        return ScanTar(package, path, compressed, StringComparison.OrdinalIgnoreCase);
    }

    private static string ScanTar(Stream package, string path, bool compressed, StringComparison comparison)
    {
        using Stream decoded = compressed ? new GZipStream(package, CompressionMode.Decompress, leaveOpen: true) : null;
        using var tar = new TarReader(decoded ?? package, leaveOpen: true);
        string script = null;

        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            if ((entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile) && Matches(entry.Name, path, comparison))
            {
                if (script != null) throw AmbiguousPath(path);
                script = entry.DataStream == null ? string.Empty : ReadScript(entry.DataStream, entry.Length);
                if (comparison == StringComparison.Ordinal) return script;
            }

            entry.DataStream?.CopyTo(Stream.Null);
        }

        return script;
    }

    private static bool Matches(string name, string path, StringComparison comparison) => !PackageArchiveSafety.IsUnsafeArchiveEntry(name)
        && string.Equals(PackageArchiveSafety.StripLeadingCurrentDirectory(name), path, comparison);

    private static DeploymentValidationException AmbiguousPath(string path) =>
        new($"More than one script in the package matches '{path}'. Use the exact path including its casing.");

    private static string ReadScript(Stream content, long size)
    {
        if (size <= PackageArchiveTextReader.MaxTextBytes && PackageArchiveTextReader.ReadBoundedText(content) is { } text)
            return text;

        throw new DeploymentValidationException($"The packaged script exceeds the {PackageArchiveTextReader.MaxTextBytes} byte limit.");
    }
}
