using System.Globalization;
using System.Reflection;
using System.Text.Json;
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
        var changes = (after ?? []).Select(p => new PublishPreviewPartDto { Name = p.Name, Now = p, Before = had.Remove(p.Name, out var old) ? old : null }).ToList();

        changes.AddRange(had.Values.Select(p => new PublishPreviewPartDto { Name = p.Name, Before = p }));

        foreach (var change in changes) change.Change = change.Before == null ? AppPartChange.Add : change.Now == null ? AppPartChange.Remove : change.Now == change.Before ? AppPartChange.Keep : AppPartChange.Change;

        return changes;
    }

    /// <summary>Every setting of a part as text, null when it is not set. Read from the type, so that a setting added later is shown to whoever approves as well.</summary>
    public static IReadOnlyList<(string Name, string Value)> SettingsOf(AppPart part)
    {
        return SettingProperties.Select(p => (JsonNamingPolicy.CamelCase.ConvertName(p.Name), TextOf(p.GetValue(part)))).ToList();
    }

    private static readonly PropertyInfo[] SettingProperties = typeof(AppPart).GetProperties().Where(p => p.Name != nameof(AppPart.Name)).ToArray();

    private static string TextOf(object value) => value switch
    {
        null or false => null,
        true => "yes",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };
}
