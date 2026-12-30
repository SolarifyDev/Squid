using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;

namespace Squid.Core.Services.Publishing.PublicValueChecks;

/// <summary>What is stored of a version's public values: where they are, which look private, and a keyed hash of each, never a value. It stays on the server: no answer carries it.</summary>
internal sealed record PublicValueRecord
{
    /// <summary>
    /// Counts the rules by which a value looks private. Raise it when a rule gets stricter: what an earlier one let through is then asked about. Not for a rule that gets milder, that would only ask people again.
    /// </summary>
    public const int CurrentRules = 1;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public int Rules { get; init; }

    /// <summary>The file it was read from. An older server that replaces a version's file leaves this record as it was.</summary>
    public string Sha256 { get; init; }

    /// <summary>The key its hashes were made with (<see cref="IPublicValueHasher.KeyMark"/>); null when there was none.</summary>
    public string KeyMark { get; init; }

    public List<RecordedPublicValue> Values { get; init; }

    public List<string> NotRead { get; init; }

    public static PublicValueRecord Of(FoundPublicValues found, int spaceId, string packageId, string sha256, IPublicValueHasher hasher) => new()
    {
        Rules = CurrentRules,
        Sha256 = sha256,
        KeyMark = hasher.KeyMark,
        Values = found.Values.Select(v => new RecordedPublicValue { Name = v.Name, File = v.File, Line = v.Line, LooksPrivate = v.LooksPrivate, Hash = hasher.Of(spaceId, packageId, v.Name, v.Value) }).ToList(),
        NotRead = [.. found.NotRead]
    };

    public string Serialize() => JsonSerializer.Serialize(this, Options);

    /// <summary>The record of the file the version has now; null when there is none, it is of another file, or it cannot be read.</summary>
    public static PublicValueRecord Read(BuiltInPackage package)
    {
        if (string.IsNullOrEmpty(package.PublicValues)) return null;

        try
        {
            var record = JsonSerializer.Deserialize<PublicValueRecord>(package.PublicValues, Options);

            return record is { Values: not null, NotRead: not null } && record.Values.TrueForAll(v => v?.Name != null && v.File != null) && string.Equals(record.Sha256, package.Sha256, StringComparison.OrdinalIgnoreCase) ? record : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Whether looking at the same files again would tell nothing more.</summary>
    public bool IsCurrent(IPublicValueHasher hasher) => Rules == CurrentRules && KeyMark == hasher.KeyMark;
}

internal sealed record RecordedPublicValue
{
    public string Name { get; init; }

    public string File { get; init; }

    public int Line { get; init; }

    public bool LooksPrivate { get; init; }

    public string Hash { get; init; }
}
