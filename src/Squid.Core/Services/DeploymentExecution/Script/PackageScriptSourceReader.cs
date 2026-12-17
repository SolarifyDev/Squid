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

        var path = PackageArchiveSafety.StripLeadingCurrentDirectory(scriptFileName?.Trim().Replace('\\', '/').TrimStart('/'));
        if (string.IsNullOrWhiteSpace(path) || path.EndsWith('/') || PackageArchiveSafety.IsUnsafeArchiveEntry(path))
            throw new DeploymentValidationException("A package-sourced Run Script needs a relative script file path inside the package.");

        try
        {
            using var package = File.OpenRead(packageFilePath);
            var header = new byte[4];
            var count = package.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
            package.Position = 0;
            var text = PackageArchiveSafety.IsZip(header[..count]) ? ReadZip(package, path) :
                PackageArchiveSafety.IsTarGz(header[..count]) ? ReadTar(new GZipStream(package, CompressionMode.Decompress), path) : ReadTar(package, path);

            return text ?? throw new DeploymentValidationException($"The script file '{scriptFileName}' was not found in the package '{Path.GetFileName(packageFilePath)}'.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new DeploymentValidationException("The acquired script package could not be read as a ZIP, TAR, or TAR.GZ archive.");
        }
    }

    private static string ReadZip(Stream package, string path)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read);
        var entry = archive.Entries.FirstOrDefault(e => e.Name.Length > 0 && ((e.ExternalAttributes >> 16) & 0xF000) is 0 or 0x8000
            && Matches(e.FullName, path));
        if (entry == null) return null;

        using var content = entry.Open();
        return ReadScript(content, entry.Length);
    }

    private static string ReadTar(Stream package, string path)
    {
        using var tar = new TarReader(package);
        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            if ((entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile) && Matches(entry.Name, path))
                return entry.DataStream == null ? string.Empty : ReadScript(entry.DataStream, entry.Length);

            entry.DataStream?.CopyTo(Stream.Null);
        }

        return null;
    }

    private static bool Matches(string name, string path) => !PackageArchiveSafety.IsUnsafeArchiveEntry(name)
        && string.Equals(PackageArchiveSafety.StripLeadingCurrentDirectory(name), path, StringComparison.OrdinalIgnoreCase);

    private static string ReadScript(Stream content, long size)
    {
        if (size <= PackageArchiveTextReader.MaxTextBytes && PackageArchiveTextReader.ReadBoundedText(content) is { } text)
            return text;

        throw new DeploymentValidationException($"The packaged script exceeds the {PackageArchiveTextReader.MaxTextBytes} byte limit.");
    }
}
