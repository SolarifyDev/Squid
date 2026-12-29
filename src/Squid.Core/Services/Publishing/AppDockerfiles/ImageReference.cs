using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.AppDockerfiles;

/// <summary>The name of an image as somebody wrote it down, and whether it says which version is meant.</summary>
internal static class ImageReference
{
    /// <summary>Docker's name for no image at all.</summary>
    public const string Nothing = "scratch";

    private const string Latest = "latest";

    // No variable, quote or backslash fits, so what is read here is what Docker looks for.
    private static readonly Regex Shape = new(@"^(?:[a-z0-9]+(?:[.\-_a-z0-9]*[a-z0-9])?(?::\d{1,5})?/)*[a-z0-9]+(?:[.\-_]+[a-z0-9]+)*(?::(?<tag>[A-Za-z0-9_][A-Za-z0-9_.\-]{0,127}))?(?<digest>@sha256:[a-f0-9]{64})?\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static bool NamesAVersion(string image)
    {
        var match = Shape.Match(image);

        if (!match.Success) return false;

        return match.Groups["digest"].Success || (match.Groups["tag"].Success && !match.Groups["tag"].Value.Equals(Latest, StringComparison.OrdinalIgnoreCase));
    }
}
