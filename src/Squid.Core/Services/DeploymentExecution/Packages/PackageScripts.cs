using System.Formats.Tar;
using System.IO.Compression;

namespace Squid.Core.Services.DeploymentExecution.Packages;

/// <summary>
/// The scripts a "Deploy a Package" step runs on the target when they are at the top of the package. A step with
/// <see cref="Squid.Message.Constants.SpecialVariables.Action.PackageRunScripts"/> set to False leaves them out.
/// </summary>
internal static class PackageScripts
{
    public static readonly IReadOnlyList<string> Names = ["PreDeploy.sh", "PostDeploy.sh", "PreDeploy.ps1", "PostDeploy.ps1"];

    /// <summary>What the step's property says: only False leaves the scripts out. Nothing, True and anything else run them.</summary>
    public static bool AreLeftOut(string runPackageScripts) => bool.TryParse(runPackageScripts, out var run) && !run;

    /// <summary>The script an entry of an archive becomes on the target, as the archive spells it; null when it becomes none. In any case, because Windows and macOS find it in any.</summary>
    public static string NameOf(string entryName)
    {
        var name = PackageArchiveSafety.StripLeadingCurrentDirectory(entryName);

        if (string.IsNullOrEmpty(name)) return null;

        // Windows drops dots and spaces at the end of a name, and writes "name:stream" into the file called name.
        name = name.Split(':')[0].TrimEnd('.', ' ');

        return Names.Contains(name, StringComparer.OrdinalIgnoreCase) ? name : null;
    }

    /// <summary>The scripts at the top of an archive, which is read the way its file extension says, as the target reads it. Null when it cannot be read: then nobody knows.</summary>
    public static IReadOnlyList<string> FindIn(string archivePath)
    {
        try
        {
            if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase)) return Distinct(EntriesOfZip(archivePath));

            if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) || archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase)) return Distinct(EntriesOfTarGz(archivePath));

            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or FormatException)
        {
            Log.Warning(ex, "[Deploy] The scripts at the top of package {ArchivePath} could not be listed", archivePath);

            return null;
        }
    }

    /// <summary>Whether a tar entry can become a file. A link counts: on the target it is found and run like one.</summary>
    public static bool CanBeFile(TarEntry entry) => entry.EntryType != TarEntryType.Directory;

    public static IReadOnlyList<string> Distinct(IEnumerable<string> entryNames) => entryNames.Select(NameOf).Where(n => n != null).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();

    private static List<string> EntriesOfZip(string path)
    {
        using var zip = ZipFile.OpenRead(path);

        return zip.Entries.Select(e => e.FullName).ToList();
    }

    private static List<string> EntriesOfTarGz(string path)
    {
        using var reader = new TarReader(new GZipStream(File.OpenRead(path), CompressionMode.Decompress), leaveOpen: false);
        var names = new List<string>();

        while (reader.GetNextEntry(copyData: false) is { } entry)
        {
            if (CanBeFile(entry)) names.Add(entry.Name);

            // The gzip stream cannot seek, so what an entry holds has to be read past before the next one.
            entry.DataStream?.CopyTo(Stream.Null);
        }

        return names;
    }
}
