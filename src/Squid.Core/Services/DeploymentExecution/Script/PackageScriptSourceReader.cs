using System.Formats.Tar;
using System.IO.Compression;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Settings.Scripts;

namespace Squid.Core.Services.DeploymentExecution.Script;

/// <summary>Reads a script file from an acquired ZIP, TAR, or gzip-compressed TAR package.</summary>
public interface IPackageScriptSourceReader : IScopedDependency
{
    string Read(string packageFilePath, string scriptFileName);
}

public sealed class PackageScriptSourceReader(RunScriptSetting setting = null) : IPackageScriptSourceReader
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
            var text = IsZip(header[..count]) ? ReadZip(package, path) :
                ReadTar(package, path, PackageArchiveSafety.IsTarGz(header[..count]));

            return text ?? throw new DeploymentValidationException($"The script file '{scriptFileName}' was not found in the package '{Path.GetFileName(packageFilePath)}'.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new DeploymentValidationException("The acquired script package could not be read as a ZIP, TAR, or TAR.GZ archive.");
        }
    }

    // An empty archive is only an end-of-central-directory record (PK\x05\x06), which the four-byte entry signature does not match.
    private static bool IsZip(byte[] header) => PackageArchiveSafety.IsZip(header)
        || header is [0x50, 0x4B, 0x05, 0x06];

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

    private string ReadTar(Stream package, string path, bool compressed)
    {
        using Stream decoded = compressed ? new GZipStream(package, CompressionMode.Decompress, leaveOpen: true) : null;
        using var bounded = PackageArchiveSafety.BoundScriptArchive(decoded ?? package, setting?.TarMaxScanMiB ?? RunScriptSetting.DefaultTarMaxScanMiB);
        using var tar = new TarReader(bounded, leaveOpen: true);

        // The exact casing wins as soon as it is seen; a differently cased entry is used only when it is the single match.
        string fallback = null;
        var fallbackCount = 0;

        while (tar.GetNextEntry(copyData: false) is { } entry)
        {
            if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile
                && !PackageArchiveSafety.IsUnsafeArchiveEntry(entry.Name))
            {
                var name = PackageArchiveSafety.StripLeadingCurrentDirectory(entry.Name);

                if (string.Equals(name, path, StringComparison.Ordinal))
                    return entry.DataStream == null ? string.Empty : ReadScript(entry.DataStream, entry.Length);

                if (string.Equals(name, path, StringComparison.OrdinalIgnoreCase))
                {
                    fallbackCount++;
                    if (fallbackCount == 1 && entry.Length <= PackageArchiveTextReader.MaxTextBytes)
                        fallback = entry.DataStream == null ? string.Empty : PackageArchiveTextReader.ReadBoundedText(entry.DataStream);
                }
            }

            // TarReader cannot skip an entry's data by itself over this stream; reading it also keeps the decompressed-byte cap counting.
            entry.DataStream?.CopyTo(Stream.Null);
        }

        if (fallbackCount > 1) throw AmbiguousPath(path);

        return fallbackCount == 1 ? fallback ?? throw ScriptSizeExceeded() : null;
    }

    private static bool Matches(string name, string path, StringComparison comparison) => !PackageArchiveSafety.IsUnsafeArchiveEntry(name)
        && string.Equals(PackageArchiveSafety.StripLeadingCurrentDirectory(name), path, comparison);

    private static DeploymentValidationException AmbiguousPath(string path) =>
        new($"More than one script in the package matches '{path}'. Use the exact path including its casing.");

    private static string ReadScript(Stream content, long size)
    {
        if (size <= PackageArchiveTextReader.MaxTextBytes && PackageArchiveTextReader.ReadBoundedText(content) is { } text)
            return text;

        throw ScriptSizeExceeded();
    }

    private static DeploymentValidationException ScriptSizeExceeded() =>
        new($"The packaged script exceeds the {PackageArchiveTextReader.MaxTextBytes} byte limit.");
}
