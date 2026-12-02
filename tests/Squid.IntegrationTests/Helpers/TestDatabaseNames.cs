using System.Globalization;
using System.Text.RegularExpressions;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// Names a test class's database uniquely per test process: <c>{logical name}_{process start, yyyyMMddHHmmss UTC}_{8 random hex}</c>, so two
/// checkouts running the same class at the same time never share, truncate or drop each other's database. The logical part is truncated to
/// keep the name within Postgres's 63-character identifier limit; the suffix never is, so the start time and the owner can always be read back.
/// <para>
/// The owning process holds a session to the <c>postgres</c> database whose <c>application_name</c> is <see cref="OwnerApplicationName"/> of
/// the suffix for its whole lifetime (see <see cref="TestDatabaseLifetime"/>). <see cref="IsLeftover"/> is the sweep's pure decision: a database
/// of this format is a leftover only when its owner session is gone, nothing is connected to it, and <see cref="OwnerGrace"/> has passed.
/// Names of the earlier format (<c>_{start}_{6 hex}</c>, written by checkouts without an owner session) keep the age-only rule, so a concurrent
/// run of such a checkout is never judged by a liveness signal it does not send.
/// </para>
/// </summary>
public static class TestDatabaseNames
{
    public const int MaxLength = 63;

    public const string OwnerApplicationPrefix = "squid-test-owner_";

    /// <summary>Age after which a database whose owner cannot be known (earlier name format), or that is still in use without its owner, is dropped.</summary>
    public static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(12);

    /// <summary>
    /// Owner sessions open before the database is created and the sweep reads databases before sessions, so an owned database is never misjudged.
    /// The grace only absorbs clock skew between hosts sharing one server (the start comes from the client clock) and must stay short: it is how
    /// long a crashed run's database can survive.
    /// </summary>
    public static readonly TimeSpan OwnerGrace = TimeSpan.FromMinutes(2);

    public static readonly string[] SweptPrefixes = ["squid_e2e_", "squid_it_", "squid_test_"];

    private const string StartFormat = "yyyyMMddHHmmss";

    private static readonly Regex OwnedSuffixPattern = new("_(?<suffix>(?<start>\\d{14})_[0-9a-f]{8})$", RegexOptions.Compiled);

    private static readonly Regex LegacySuffixPattern = new("_(?<start>\\d{14})_[0-9a-f]{6}$", RegexOptions.Compiled);

    private static readonly string ProcessToken = Guid.NewGuid().ToString("N")[..8];

    private static readonly DateTime ProcessStartedUtc = DateTime.UtcNow;

    public static string ForProcess(string logicalName) => Build(logicalName, ProcessStartedUtc, ProcessToken);

    public static string ProcessOwnerApplicationName => OwnerApplicationPrefix + Suffix(ProcessStartedUtc, ProcessToken);

    public static string Build(string logicalName, DateTime startedUtc, string token)
    {
        var suffix = "_" + Suffix(startedUtc, token);
        var logical = logicalName.ToLowerInvariant();

        return logical[..Math.Min(logical.Length, MaxLength - suffix.Length)].TrimEnd('_') + suffix;
    }

    private static string Suffix(DateTime startedUtc, string token) => $"{startedUtc.ToString(StartFormat, CultureInfo.InvariantCulture)}_{token}";

    /// <summary>The <c>application_name</c> of the session that owns <paramref name="databaseName"/>; null for names without an owner.</summary>
    public static string OwnerApplicationName(string databaseName)
    {
        var match = OwnedSuffixPattern.Match(databaseName);

        return match.Success ? OwnerApplicationPrefix + match.Groups["suffix"].Value : null;
    }

    public static bool TryParseStarted(string databaseName, out DateTime startedUtc)
    {
        startedUtc = default;

        var match = OwnedSuffixPattern.Match(databaseName);

        if (!match.Success) match = LegacySuffixPattern.Match(databaseName);

        return match.Success && DateTime.TryParseExact(match.Groups["start"].Value, StartFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out startedUtc);
    }

    public static bool IsLeftover(string databaseName, bool isInvalid, bool hasSessions, bool hasOwner, DateTime nowUtc)
    {
        if (!SweptPrefixes.Any(p => databaseName.StartsWith(p, StringComparison.Ordinal))) return false;

        if (isInvalid) return true;

        if (!TryParseStarted(databaseName, out var startedUtc)) return false;

        var age = nowUtc - startedUtc;

        if (OwnerApplicationName(databaseName) == null) return age > LeftoverAge;

        if (hasOwner || age <= OwnerGrace) return false;

        return !hasSessions || age > LeftoverAge;
    }
}
