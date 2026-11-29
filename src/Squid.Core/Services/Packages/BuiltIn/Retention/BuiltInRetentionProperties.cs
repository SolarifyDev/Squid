using System.Globalization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Message.Constants;

namespace Squid.Core.Services.Packages.BuiltIn.Retention;

/// <summary>What the space's built-in feed keeps, and when it last ran.</summary>
public sealed record BuiltInRetentionSettings(bool KeepForever, int? Days, DateTimeOffset? LastRunDate, int? LastRunDeletedCount);

/// <summary>
/// Retention is kept as extra keys of the built-in feed's <c>Properties</c> JSON, next to <c>StoreId</c>, so it needs no migration. The key names are stored data:
/// renaming one would silently turn every space's retention off. What is absent, or unusable (days outside the allowed range), means keep forever: the way the
/// feed behaved before retention existed.
/// </summary>
public static class BuiltInRetentionProperties
{
    public const string KeepForeverKey = "RetentionKeepForever";

    public const string DaysKey = "RetentionDays";

    public const string LastRunDateKey = "RetentionLastRunDate";

    public const string LastRunDeletedCountKey = "RetentionLastRunDeletedCount";

    public static BuiltInRetentionSettings Read(ExternalFeed feed)
    {
        var properties = ExternalFeedProperties.ParseAll(feed);
        var days = ReadDays(properties);
        var enabled = properties.TryGetValue(KeepForeverKey, out var raw) && bool.TryParse(raw, out var keepForever) && !keepForever && days != null;

        return new BuiltInRetentionSettings(!enabled, enabled ? days : null, ReadLastRunDate(properties), ReadLastRunDeletedCount(properties));
    }

    /// <summary>The feed's properties JSON with the retention keys set; every other key (the store, the last run) is kept. Keeping forever drops the days.</summary>
    public static string Write(ExternalFeed feed, bool keepForever, int? days)
    {
        var properties = ExternalFeedProperties.ParseAll(feed);

        properties[KeepForeverKey] = keepForever ? bool.TrueString.ToLowerInvariant() : bool.FalseString.ToLowerInvariant();

        if (keepForever || days == null)
            properties.Remove(DaysKey);
        else
            properties[DaysKey] = days.Value.ToString(CultureInfo.InvariantCulture);

        return ExternalFeedProperties.Serialize(properties);
    }

    /// <summary>
    /// The properties of an edit of the built-in feed, with the retention keys of the feed as it was. An edit replaces the whole properties JSON with what the person's
    /// form carries, and a form that does not know these keys would silently turn retention off and forget the last run; the retention endpoints are their only writer.
    /// </summary>
    public static string Preserve(string previousProperties, string editedProperties)
    {
        var previous = ExternalFeedProperties.ParseAll(new ExternalFeed { Properties = previousProperties });
        var edited = ExternalFeedProperties.ParseAll(new ExternalFeed { Properties = editedProperties });

        foreach (var key in new[] { KeepForeverKey, DaysKey, LastRunDateKey, LastRunDeletedCountKey })
        {
            if (previous.TryGetValue(key, out var value))
                edited[key] = value;
            else
                edited.Remove(key);
        }

        return ExternalFeedProperties.Serialize(edited);
    }

    private static int? ReadDays(Dictionary<string, string> properties)
    {
        if (!properties.TryGetValue(DaysKey, out var raw) || !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days)) return null;

        return days is >= BuiltInFeed.MinRetentionDays and <= BuiltInFeed.MaxRetentionDays ? days : null;
    }

    private static DateTimeOffset? ReadLastRunDate(Dictionary<string, string> properties)
    {
        return properties.TryGetValue(LastRunDateKey, out var raw) && DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date) ? date : null;
    }

    private static int? ReadLastRunDeletedCount(Dictionary<string, string> properties)
    {
        return properties.TryGetValue(LastRunDeletedCountKey, out var raw) && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) ? count : null;
    }
}
