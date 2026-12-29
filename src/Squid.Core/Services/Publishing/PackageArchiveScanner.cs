namespace Squid.Core.Services.Publishing;

/// <summary>
/// What one pass over an archive found. <see cref="Count"/> is every file; only the first <see cref="PackageArchiveScanner.MaxRetainedNames"/> names are kept.
/// <see cref="Root"/>, <see cref="Present"/> and <see cref="Texts"/> are computed from every file, so they do not depend on where in the archive a file sits.
/// </summary>
public sealed class PackageArchiveScan
{
    public List<string> Names { get; } = new();

    public int Count { get; set; }

    /// <summary>The single top-level folder every file sits under, or empty.</summary>
    public string Root { get; set; } = string.Empty;

    /// <summary>Full paths of the files that match a probe, whether or not the archive is wrapped in a folder.</summary>
    public HashSet<string> Present { get; } = new(StringComparer.Ordinal);

    /// <summary>The text of the files that match a read, by full path.</summary>
    public Dictionary<string, string> Texts { get; } = new(StringComparer.Ordinal);

    /// <summary>The first characters of the files of which only the start is wanted, by full path.</summary>
    public Dictionary<string, string> Starts { get; } = new(StringComparer.Ordinal);

    /// <summary>Full paths of matching files too big to read.</summary>
    public HashSet<string> Oversized { get; } = new(StringComparer.Ordinal);

    /// <summary>Full paths of files that match a pattern and were not read: too many, or too big.</summary>
    public HashSet<string> PatternFilesNotRead { get; } = new(StringComparer.Ordinal);

    /// <summary>The text of the environment files, by full path. Apart from <see cref="Texts"/>, where no inspector finds it: whatever an inspector is given may end up in the facts.</summary>
    internal Dictionary<string, string> PrivateTexts { get; } = new(StringComparer.Ordinal);

    /// <summary>Full paths of environment files that were not read: too big, or there more than once, so that it is not known which one counts.</summary>
    internal HashSet<string> PrivateNotRead { get; } = new(StringComparer.Ordinal);

    /// <summary>The relative paths the scan was asked to read, so a later read of anything else is known to be a different request.</summary>
    public IReadOnlySet<string> Reads { get; init; } = new HashSet<string>();
}

/// <summary>
/// Collects what package inspection needs from the files of an archive as another walk goes over them (the push's safety walk, which reads every file anyway): a
/// capped list of names, the paths of the probed files, and the text of the small files to read. A probed or read path is matched at the archive's top level and inside
/// its first top-level folder, which is the only folder that can turn out to be the effective root. The walk calls <see cref="Observe"/> for each file before it
/// reads it, and <see cref="Captured"/> with the text when <see cref="Observe"/> asked for it.
/// </summary>
public sealed class PackageArchiveScanner(IReadOnlySet<string> probes, IReadOnlySet<string> reads, IReadOnlyCollection<string> privateReads = null, IReadOnlySet<string> starts = null)
{
    public const int MaxRetainedNames = 5000;

    /// <summary>The most files read for one pattern. The first ones in the archive are taken. Each pattern has its own count, so many project files do not hide a Dockerfile.</summary>
    public const int MaxPatternFiles = 20;

    /// <summary>The most text kept of the files read for one pattern. Its alone, so that they take nothing from another pattern or from a file looked for by its name.</summary>
    public const int MaxPatternTextLength = 1024 * 1024;

    /// <summary>The most text kept of the files read by name, all of them together. A file that would go over it counts as too big to read.</summary>
    public const int MaxTotalTextLength = 4 * 1024 * 1024;

    /// <summary>How many bytes are read of a file of which only the start is wanted.</summary>
    public const int MaxStartBytes = 1024;

    // What macOS adds to an archive: a resource-fork copy of every file (its zip puts them under this folder, its tar next to the real one as "._name") and Finder's
    // .DS_Store. None of it is content, so it must not count or hide a wrapper folder.
    private const string MacResourceForkFolder = "__MACOSX/";
    private const string MacResourceForkPrefix = "._";
    private const string MacFolderSettings = ".DS_Store";

    private readonly PackageArchiveScan _scan = new() { Reads = reads };
    private readonly PatternFiles[] _patterns = reads.Where(PackageFilePattern.IsPattern).Select(p => new PatternFiles(p)).ToArray();
    private int _textLength;
    private bool _hasTopLevelFile;
    private bool _hasSecondFolder;
    private string _firstFolder;

    /// <summary>Takes note of one file. True when its text is wanted: the caller then passes it to <see cref="Captured"/>.</summary>
    public bool Observe(string path)
    {
        if (IsMacExtra(path)) return false;

        _scan.Count++;

        TrackRoot(path);

        // No file system can hold such a name, so the file gets another one when it is unpacked. Nothing is said about it under this one; only what a build could make public is still asked about.
        if (path.Contains('\0')) return IsPrivate(path);

        if (_scan.Names.Count < MaxRetainedNames) _scan.Names.Add(path);

        if (Matches(probes, path) || Matches(reads, path)) _scan.Present.Add(path);

        if (IsPrivate(path)) return true;

        return (Matches(reads, path) || MatchesPattern(path)) && !_scan.Texts.ContainsKey(path) && !_scan.Oversized.Contains(path);
    }

    /// <summary>The text of a file <see cref="Observe"/> asked for, or null when it was too big to keep.</summary>
    public void Captured(string path, string text)
    {
        if (IsPrivate(path))
        {
            KeepPrivate(Plain(path), text);
            return;
        }

        if (Array.Find(_patterns, p => p.Paths.Contains(path)) is { } pattern) Keep(path, text, ref pattern.TextLength, MaxPatternTextLength, _scan.PatternFilesNotRead);
        else Keep(path, text, ref _textLength, MaxTotalTextLength, _scan.Oversized);
    }

    /// <summary>Whether the first <see cref="MaxStartBytes"/> of the file are wanted, however big it is: the caller then passes them to <see cref="CapturedStart"/>.</summary>
    public bool WantsStartOf(string path) => starts != null && Matches(starts, path);

    public void CapturedStart(string path, string text) => _scan.Starts[path] = text;

    // Each of these few files may be as big as any file that is read, so none is left out because of another one.
    private void KeepPrivate(string path, string text)
    {
        if (text == null || !_scan.PrivateTexts.TryAdd(path, text)) _scan.PrivateNotRead.Add(path);
    }

    // Matched as a file system may: with a needless "." in the path, and in any case. One file too many only asks more.
    private bool IsPrivate(string path) => privateReads != null && privateReads.Any(f => path.EndsWith(f, StringComparison.OrdinalIgnoreCase)) && privateReads.Contains(WithoutFirstFolder(Plain(path)), StringComparer.OrdinalIgnoreCase);

    private static string WithoutFirstFolder(string path) => path[(path.IndexOf('/') + 1)..];

    private static string Plain(string path) => string.Join('/', path.Split('/').Where(p => p is not ("" or ".")));

    private void Keep(string path, string text, ref int total, int limit, HashSet<string> tooBig)
    {
        if (text == null || total + text.Length > limit)
        {
            tooBig.Add(path);
            return;
        }

        total += text.Length;
        _scan.Texts[path] = text;
    }

    public PackageArchiveScan Finish()
    {
        _scan.Root = _firstFolder != null && !_hasTopLevelFile && !_hasSecondFolder ? _firstFolder : string.Empty;

        return _scan;
    }

    private static bool IsMacExtra(string path)
    {
        var name = path[(path.LastIndexOf('/') + 1)..];

        return path.StartsWith(MacResourceForkFolder, StringComparison.Ordinal) || name.StartsWith(MacResourceForkPrefix, StringComparison.Ordinal) || name == MacFolderSettings;
    }

    // Tracks, as files go by, whether they all sit under one folder: a file at the top, or a second folder, means they do not.
    private void TrackRoot(string path)
    {
        var slash = path.IndexOf('/');

        if (slash < 0) _hasTopLevelFile = true;
        else if (_firstFolder == null) _firstFolder = path[..slash];
        else if (!path.StartsWith(_firstFolder + "/", StringComparison.Ordinal)) _hasSecondFolder = true;
    }

    private bool MatchesPattern(string path)
    {
        if (Array.Find(_patterns, p => PackageFilePattern.Matches(p.Pattern, path)) is not { } pattern) return false;

        if (pattern.Paths.Count < MaxPatternFiles) return pattern.Paths.Add(path);

        if (!pattern.Paths.Contains(path)) _scan.PatternFilesNotRead.Add(path);

        return false;
    }

    private bool Matches(IReadOnlySet<string> wanted, string path)
    {
        if (wanted.Count == 0) return false;

        return wanted.Contains(path) || (_firstFolder != null && path.StartsWith(_firstFolder + "/", StringComparison.Ordinal) && wanted.Contains(path[(_firstFolder.Length + 1)..]));
    }

    /// <summary>The files taken for one pattern so far, and how much text they had.</summary>
    private sealed class PatternFiles(string pattern)
    {
        public string Pattern { get; } = pattern;

        public HashSet<string> Paths { get; } = new(StringComparer.Ordinal);

        public int TextLength;
    }
}
