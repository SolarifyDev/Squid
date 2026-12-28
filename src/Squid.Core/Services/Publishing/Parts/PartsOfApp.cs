using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Parts;

/// <summary>
/// The parts an app is published with. Null: it is one program and never was anything else. An empty list: it is one program now and had parts before, so whatever runs it must still know how to take the others away.
/// </summary>
internal static class PartsOfApp
{
    /// <summary>What the request gives, else what the app has: a new version of the package never changes them.</summary>
    public static List<AppPart> Choose(IReadOnlyList<AppPart> given, PublishedProjectMarker app)
    {
        if (given == null) return app?.Parts?.ToList();
        if (given.Count == 0) return app?.Parts == null ? null : [];

        return AppPartRules.Checked(given);
    }

    public static bool AreSame(IReadOnlyList<AppPart> one, IReadOnlyList<AppPart> other) => (one ?? []).SequenceEqual(other ?? []);

    /// <summary>What becomes of each part, those that go last.</summary>
    public static List<PublishPreviewPartDto> Changes(IReadOnlyList<AppPart> before, IReadOnlyList<AppPart> after)
    {
        var had = (before ?? []).ToDictionary(p => p.Name, StringComparer.Ordinal);
        var changes = (after ?? []).Select(p => new PublishPreviewPartDto { Name = p.Name, Command = p.Command, Change = !had.Remove(p.Name, out var old) ? AppPartChange.Add : old == p ? AppPartChange.Keep : AppPartChange.Change }).ToList();

        changes.AddRange(had.Keys.Select(name => new PublishPreviewPartDto { Name = name, Change = AppPartChange.Remove }));

        return changes;
    }
}
