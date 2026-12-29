using System.Formats.Tar;
using System.IO.Compression;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.Git;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Security.Redaction;
using Squid.Core.Services.Security.Redaction.Exceptions;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Constants;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.Reading;

/// <summary>Reads chosen files out of an archive on disk. It goes over the archive twice, first for the names and then for the chosen files, so the files that matter most come first whatever their place in the archive.</summary>
internal sealed class PackageTextArchive(string path, PackageReadingSetting setting, CancellationToken ct)
{
    private const int LinkType = 0xA000;
    private const int TypeBits = 0xF000;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private readonly PackageTexts _result = new();

    /// <summary>One entry that is no folder. Two can have one path: whoever unpacks the archive ends up with the last.</summary>
    private sealed record Entry(int Index, string Path, long Length, bool IsFile);

    public PackageTexts Read(IReadOnlyList<string> wanted)
    {
        try
        {
            var format = BuiltInPackageFormats.Detect(path);
            var entries = List(format);
            var named = entries.Where(e => e.Path.Length <= setting.MaxNameLength).ToList();
            var texts = ReadTexts(format, Choose(named, wanted));

            return _result with { Names = named.Take(setting.MaxNames).Select(e => ShownPath(e.Path)).ToList(), FileCount = entries.Count, Files = texts };
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnsupportedPackageFormatException)
        {
            throw new PackageArchiveRejectedException(PackageArchiveInspector.DamagedArchive, ex);
        }
    }

    private List<Entry> List(BuiltInPackageFormat format)
    {
        var entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

        Walk(format, (entry, _) => entries[entry.Path] = entry);

        return entries.Values.ToList();
    }

    // In the order they were asked for, each once.
    private List<Entry> Choose(List<Entry> entries, IReadOnlyList<string> wanted)
    {
        var byPath = entries.ToDictionary(e => e.Path, StringComparer.Ordinal);
        var chosen = new List<Entry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        long total = 0;

        foreach (var file in wanted)
        {
            foreach (var entry in Find(byPath, entries, file).Where(e => seen.Add(e.Path)))
            {
                if (ReasonNotToOpen(entry) is { } reason) Leave(entry.Path, reason);
                else if (chosen.Count >= setting.MaxFiles || total + entry.Length > setting.MaxTotalBytes) Leave(entry.Path, PackageFileNotReadReasons.OverLimit);
                else
                {
                    total += entry.Length;
                    chosen.Add(entry);
                }
            }
        }

        return chosen;
    }

    private IEnumerable<Entry> Find(Dictionary<string, Entry> byPath, List<Entry> entries, string wanted)
    {
        if (PackageFilePattern.IsPattern(wanted)) return entries.Where(e => PackageFilePattern.Matches(wanted, e.Path));
        if (byPath.TryGetValue(wanted, out var entry)) return [entry];

        Leave(wanted, PackageFileNotReadReasons.NotFound);

        return [];
    }

    private string ReasonNotToOpen(Entry entry)
    {
        if (PackageArchiveSafety.IsUnsafeArchiveEntry(entry.Path)) return PackageFileNotReadReasons.OutsidePackage;
        if (GitSecretFiles.MayHoldSecret(entry.Path)) return PackageFileNotReadReasons.MayHoldSecret;
        if (!entry.IsFile) return PackageFileNotReadReasons.NotAFile;

        return entry.Length > setting.MaxFileBytes ? PackageFileNotReadReasons.TooLarge : null;
    }

    private void Leave(string file, string reason)
    {
        if (_result.NotRead.Count < setting.MaxNames && file.Length <= setting.MaxNameLength) _result.NotRead.Add(new PackageFileNotRead(ShownPath(file), reason));
    }

    private string ShownPath(string file)
    {
        try
        {
            return SecretRedactor.RedactPath(file, setting.MaxTimePerFile, ct);
        }
        catch (RedactionTimedOutException)
        {
            return SecretRedactor.Marker;
        }
    }

    private List<PackageTextContent> ReadTexts(BuiltInPackageFormat format, List<Entry> chosen)
    {
        var texts = new Dictionary<int, PackageTextContent>();
        var indexes = chosen.Select(e => e.Index).ToHashSet();

        if (chosen.Count == 0) return [];

        Walk(format, (entry, read) =>
        {
            if (indexes.Contains(entry.Index) && ReadText(entry, read) is { } text) texts[entry.Index] = text;
        });

        return chosen.Where(e => texts.ContainsKey(e.Index)).Select(e => texts[e.Index]).ToList();
    }

    private PackageTextContent ReadText(Entry entry, Func<byte[]> read)
    {
        if (Decode(read()) is not { } text) return NotRead(entry, PackageFileNotReadReasons.NotText);

        try
        {
            var redacted = SecretRedactor.Redact(entry.Path, text, setting.MaxTimePerFile, ct);

            return new PackageTextContent(ShownPath(entry.Path), redacted.Text, redacted.Hidden);
        }
        catch (RedactionTimedOutException)
        {
            return NotRead(entry, PackageFileNotReadReasons.NotChecked);
        }
    }

    private PackageTextContent NotRead(Entry entry, string reason)
    {
        Leave(entry.Path, reason);

        return null;
    }

    // Never more than the limit, whatever size the archive declares.
    private byte[] ReadBounded(Stream data)
    {
        var buffer = new byte[setting.MaxFileBytes];

        return buffer[..data.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false)];
    }

    private byte[] ReadBounded(ZipArchiveEntry entry)
    {
        using var data = entry.Open();

        return ReadBounded(data);
    }

    private static string Decode(byte[] bytes)
    {
        if (bytes.Contains((byte)0)) return null;

        try
        {
            return StrictUtf8.GetString(bytes).TrimStart('\uFEFF');
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private void Walk(BuiltInPackageFormat format, Action<Entry, Func<byte[]>> visit)
    {
        if (format == BuiltInPackageFormat.Zip) WalkZip(visit);
        else WalkTarGz(visit);
    }

    private void WalkZip(Action<Entry, Func<byte[]>> visit)
    {
        using var zip = ZipFile.OpenRead(path);

        EnsureNotTooMany(zip.Entries.Count);

        for (var i = 0; i < zip.Entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            var entry = zip.Entries[i];

            if (entry.Name.Length > 0) visit(new Entry(i, Normalize(entry.FullName), entry.Length, !entry.IsEncrypted && ((entry.ExternalAttributes >> 16) & TypeBits) != LinkType), () => ReadBounded(entry));
        }
    }

    private void WalkTarGz(Action<Entry, Func<byte[]>> visit)
    {
        using var unpacked = new LimitedReadStream(new GZipStream(File.OpenRead(path), CompressionMode.Decompress), setting.MaxUnpackedBytes, ct);
        using var reader = new TarReader(unpacked, leaveOpen: true);

        for (var i = 0; reader.GetNextEntry(copyData: false) is { } entry; i++)
        {
            EnsureNotTooMany(i + 1);

            var isFile = entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile;

            if (entry.EntryType != TarEntryType.Directory) visit(new Entry(i, Normalize(entry.Name), entry.Length, isFile), () => ReadBounded(entry.DataStream ?? Stream.Null));

            // The unpacked stream cannot go back or skip: the rest of the entry has to be read past before the next one.
            entry.DataStream?.CopyTo(Stream.Null);
        }
    }

    private static void EnsureNotTooMany(int entries)
    {
        if (entries > BuiltInFeed.MaxArchiveEntries)
            throw new PackageArchiveLimitExceededException($"has more than {BuiltInFeed.MaxArchiveEntries} entries");
    }

    private static string Normalize(string name) => PackageArchiveSafety.StripLeadingCurrentDirectory(name);
}
