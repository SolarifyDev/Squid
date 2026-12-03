namespace Squid.Tentacle.Certificate;

/// <summary>
/// A server thumbprint an agent will learn over the wire must be a SHA-1 certificate thumbprint (40 hex characters),
/// normalised to the upper-case form Halibut compares. Anything else is dropped, never trusted.
/// </summary>
public static class ServerThumbprintFormat
{
    public const int Length = 40;

    public const int MaxAnnounced = 4;

    public static bool IsValid(string value) => value != null && value.Trim().Length == Length && value.Trim().All(Uri.IsHexDigit);

    public static IReadOnlyList<string> NormalizeAll(IEnumerable<string> values) => Normalize(values).Take(MaxAnnounced).ToList();

    /// <summary>Same normalisation without the per-announcement cap (the retired set accumulates across announcements).</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string> values)
    {
        if (values == null) return Array.Empty<string>();

        return values.Where(IsValid).Select(v => v.Trim().ToUpperInvariant()).Distinct().ToList();
    }
}
