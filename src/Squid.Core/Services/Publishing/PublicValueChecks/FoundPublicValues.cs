using Squid.Core.Services.Publishing.Inspectors.Variables;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>The public values of one upload, in memory only: they are judged and hashed for its record, and gone with the request.</summary>
/// <param name="NotRead">The environment files that could not be looked through. What they hold is not known, so it counts as private.</param>
internal sealed record FoundPublicValues(IReadOnlyList<PublicValue> Values, IReadOnlyList<string> NotRead)
{
    /// <summary>More public values than this in one file, and it counts as not read.</summary>
    public const int MaxPerFile = 200;

    public const int MaxNameLength = 200;

    public static FoundPublicValues None { get; } = new([], []);

    /// <summary>Null when reading them failed: the upload goes on, and what is not known is asked for when it is published.</summary>
    public static FoundPublicValues Of(PackageArchiveScan scan)
    {
        try
        {
            return Read(scan);
        }
        catch (Exception ex)
        {
            // Only the type: a failed match carries the text it was looking through.
            Log.Warning("The public values of an upload could not be read ({Error}); the upload goes on without them", ex.GetType().Name);

            return null;
        }
    }

    private static FoundPublicValues Read(PackageArchiveScan scan)
    {
        var root = scan.Root.Length > 0 ? scan.Root + "/" : string.Empty;
        var values = new List<PublicValue>();
        var notRead = scan.PrivateNotRead.Where(IsOfTheProject).Select(Relative).ToList();

        foreach (var (path, text) in scan.PrivateTexts.Where(t => IsOfTheProject(t.Key)).OrderBy(t => t.Key, StringComparer.Ordinal))
        {
            var found = PublicValues.Read(Relative(path), text);

            if (found.Count > MaxPerFile || found.Any(v => v.Name.Length > MaxNameLength)) notRead.Add(Relative(path));
            else values.AddRange(found);
        }

        return new FoundPublicValues(values, [.. notRead.Order(StringComparer.Ordinal)]);

        bool IsOfTheProject(string path) => path.StartsWith(root, StringComparison.Ordinal) && !path[root.Length..].Contains('/');

        string Relative(string path) => path[root.Length..];
    }
}
