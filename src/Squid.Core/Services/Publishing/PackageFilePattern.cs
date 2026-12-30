namespace Squid.Core.Services.Publishing;

/// <summary>An entry of <see cref="IPackageInspector.FilesToRead"/> for files whose name is not known beforehand: <c>*</c> followed by an ending, such as <c>*.csproj</c>, or <c>*/Dockerfile</c> for one in any folder. <c>*/Dockerfile.*</c> stands for every name that begins so, at the top as well.</summary>
internal static class PackageFilePattern
{
    /// <summary>How many folders deep a match may sit, a wrapper folder included.</summary>
    public const int MaxDepth = 4;

    public static bool IsPattern(string wanted) => wanted.StartsWith('*');

    // What a package manager brought in is not the project's own.
    private static readonly string[] ForeignFolders = ["node_modules", "vendor"];

    public static bool Matches(string pattern, string path)
    {
        if (!MatchesName(pattern, path)) return false;

        var folders = path.Split('/')[..^1];

        return folders.Length <= MaxDepth && !folders.Any(f => ForeignFolders.Contains(f, StringComparer.Ordinal));
    }

    private static bool MatchesName(string pattern, string path)
    {
        if (!pattern.EndsWith('*')) return path.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase);

        return path[(path.LastIndexOf('/') + 1)..].StartsWith(pattern[2..^1], StringComparison.OrdinalIgnoreCase);
    }
}
