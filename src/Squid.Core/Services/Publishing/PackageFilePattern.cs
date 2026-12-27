namespace Squid.Core.Services.Publishing;

/// <summary>An entry of <see cref="IPackageInspector.FilesToRead"/> for files whose name is not known beforehand: <c>*</c> followed by an ending, such as <c>*.csproj</c>.</summary>
internal static class PackageFilePattern
{
    /// <summary>How many folders deep a match may sit, a wrapper folder included.</summary>
    public const int MaxDepth = 4;

    public static bool IsPattern(string wanted) => wanted.StartsWith('*');

    public static bool Matches(string pattern, string path) => path.EndsWith(pattern[1..], StringComparison.OrdinalIgnoreCase) && path.Count(c => c == '/') <= MaxDepth;
}
