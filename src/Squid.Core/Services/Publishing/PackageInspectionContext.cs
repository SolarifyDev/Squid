using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>
/// What an inspector gets: the package's facts so far (the effective root and file count are already in), and bounded access to its files. Paths an inspector
/// passes are relative to the effective root. Files an inspector declared in <see cref="IPackageInspector.FilesToProbe"/> and
/// <see cref="IPackageInspector.FilesToRead"/> were found and read in the one pass over the archive; anything else is looked up in the retained names, or read
/// with a pass of its own. A file bigger than <see cref="PackageArchiveTextReader.MaxTextBytes"/> is never read, and is recorded in the
/// <see cref="PackageFactKeys.FilesOversized"/> fact. Every fact value is cut to <see cref="MaxValueLength"/> characters.
/// </summary>
public sealed class PackageInspectionContext
{
    public const int MaxValueLength = 512;

    public const string TruncationMarker = "...[truncated]";

    private readonly Func<string, CancellationToken, Task<string>> _readFile;
    private readonly PackageArchiveScan _scan;
    private readonly SortedSet<string> _oversized = new(StringComparer.Ordinal);

    /// <param name="readFile">Reads a file that was not declared to the scan, by full path, with a pass over the archive of its own.</param>
    public PackageInspectionContext(PackageArchiveScan scan, Func<string, CancellationToken, Task<string>> readFile)
    {
        _readFile = readFile;
        _scan = scan;

        Facts = new PackageFacts();

        Set(PackageFactKeys.ArchiveWrapped, scan.Root.Length > 0 ? PackageFactKeys.True : "false");
        Set(PackageFactKeys.ArchiveRoot, scan.Root);
        Set(PackageFactKeys.FilesCount, scan.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (scan.Count > scan.Names.Count) SetTrue(PackageFactKeys.FilesTruncated);

        if (scan.PatternFilesNotRead.Count > 0) AddFinding(NotRead(scan.PatternFilesNotRead));
    }

    public PackageFacts Facts { get; }

    /// <summary>The effective root with a trailing slash, or empty when the archive is not wrapped in a single folder.</summary>
    public string RootPrefix => _scan.Root.Length > 0 ? _scan.Root + "/" : string.Empty;

    /// <summary>The first <see cref="PackageArchiveScanner.MaxRetainedNames"/> file paths, relative to the effective root. Not the whole archive when <see cref="PackageFactKeys.FilesTruncated"/> is set.</summary>
    public IEnumerable<string> RelativeFiles() => _scan.Names.Where(n => n.StartsWith(RootPrefix, StringComparison.Ordinal)).Select(n => n[RootPrefix.Length..]);

    /// <summary>Whether the file exists. Reliable for a file declared in <see cref="IPackageInspector.FilesToProbe"/> or <see cref="IPackageInspector.FilesToRead"/>, wherever it sits in the archive.</summary>
    public bool HasFile(string relativePath)
    {
        var full = RootPrefix + relativePath;

        return _scan.Present.Contains(full) || _scan.Names.Contains(full, StringComparer.Ordinal);
    }

    /// <summary>Records a fact, cut to <see cref="MaxValueLength"/> characters with <see cref="TruncationMarker"/> at the end when it was longer.</summary>
    public void Set(string key, string value) => Facts.Values[key] = Cap(value);

    public void SetTrue(string key) => Facts.Values[key] = PackageFactKeys.True;

    /// <summary>Records something found together with where it was found.</summary>
    public void AddFinding(PackageFinding finding) => (Facts.Findings ??= []).Add(finding);

    /// <summary>Records an environment variable the project says it reads.</summary>
    public void AddVariable(PackageVariable variable) => (Facts.Variables ??= []).Add(variable);

    /// <summary>Records the programs the project runs as.</summary>
    public void SetParts(List<PackagePart> parts) => Facts.Parts = parts;

    /// <summary>The file's text, or null when it is absent or too big to read.</summary>
    public async Task<string> TryReadTextAsync(string relativePath, CancellationToken ct)
    {
        var path = RootPrefix + relativePath;

        if (_scan.Oversized.Contains(path)) return RecordOversized(path);

        if (_scan.Texts.TryGetValue(path, out var text)) return text;

        if (_scan.Reads.Contains(relativePath)) return null;

        return await _readFile(path, ct).ConfigureAwait(false);
    }

    /// <summary>The files read during the scan for one entry of <see cref="IPackageInspector.FilesToRead"/>, in the order of their paths: one at most for a path, several for a pattern such as <c>*.csproj</c>. A named file too big to read is recorded, as for <see cref="TryReadTextAsync"/>.</summary>
    public IEnumerable<PackageTextFile> TextsOf(string wanted)
    {
        if (PackageFilePattern.IsPattern(wanted)) return _scan.Texts.Keys.Where(p => PackageFilePattern.Matches(wanted, p) && p.StartsWith(RootPrefix, StringComparison.Ordinal)).Order(StringComparer.Ordinal).Select(TextFile);

        var path = RootPrefix + wanted;

        if (_scan.Oversized.Contains(path)) RecordOversized(path);

        return _scan.Texts.ContainsKey(path) ? [TextFile(path)] : [];
    }

    /// <summary>The start of a file declared in <see cref="IPackageInspector.FilesToReadTheStartOf"/>, or null when it is absent.</summary>
    public string StartOf(string relativePath) => _scan.Starts.GetValueOrDefault(RootPrefix + relativePath);

    private PackageTextFile TextFile(string path) => new(path[RootPrefix.Length..], _scan.Texts[path]);

    internal static string Cap(string value)
    {
        if (value == null) return string.Empty;

        return value.Length <= MaxValueLength ? value : value[..(MaxValueLength - TruncationMarker.Length)] + TruncationMarker;
    }

    private PackageFinding NotRead(IReadOnlyCollection<string> paths)
    {
        var first = paths.Min(StringComparer.Ordinal)[RootPrefix.Length..];

        return new PackageFinding { Key = PackageFindingKeys.FilesNotRead, Value = paths.Count.ToString(System.Globalization.CultureInfo.InvariantCulture), Source = new PackageFindingSource { File = Cap(first) }, Confidence = FindingConfidence.High };
    }

    private string RecordOversized(string path)
    {
        _oversized.Add(path);

        Set(PackageFactKeys.FilesOversized, string.Join(", ", _oversized));

        return null;
    }
}

/// <summary>A file of the package that was read, by its path relative to the effective root.</summary>
public sealed record PackageTextFile(string Path, string Text);
