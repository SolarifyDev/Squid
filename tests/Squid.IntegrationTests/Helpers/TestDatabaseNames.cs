using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// Names a test class's database uniquely per test process: <c>{logical name}_{process start, yyyyMMddHHmmss UTC}_{6 random hex}</c>, so two
/// checkouts running the same class at the same time never share, truncate or drop each other's database. The logical part is truncated to
/// keep the name within Postgres's 63-character identifier limit; the suffix never is, so the start time can always be read back. A sweep
/// drops what interrupted runs left behind: databases of the test prefixes whose start time is older than <see cref="LeftoverAge"/>, and
/// databases Postgres marks invalid (an interrupted DROP). A run in progress is never older than that, so it is never touched.
/// </summary>
public static class TestDatabaseNames
{
    public const int MaxLength = 63;

    public static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(12);

    public static readonly string[] SweptPrefixes = ["squid_e2e_", "squid_it_", "squid_test_"];

    private const string StartFormat = "yyyyMMddHHmmss";

    private static readonly Regex SuffixPattern = new("_(?<start>\\d{14})_[0-9a-f]{6}$", RegexOptions.Compiled);

    private static readonly string ProcessToken = Guid.NewGuid().ToString("N")[..6];

    private static readonly DateTime ProcessStartedUtc = DateTime.UtcNow;

    private static int _swept;

    public static string ForProcess(string logicalName) => Build(logicalName, ProcessStartedUtc, ProcessToken);

    public static string Build(string logicalName, DateTime startedUtc, string token)
    {
        var suffix = $"_{startedUtc.ToString(StartFormat, CultureInfo.InvariantCulture)}_{token}";
        var logical = logicalName.ToLowerInvariant();

        return logical[..Math.Min(logical.Length, MaxLength - suffix.Length)].TrimEnd('_') + suffix;
    }

    public static bool TryParseStarted(string databaseName, out DateTime startedUtc)
    {
        startedUtc = default;

        var match = SuffixPattern.Match(databaseName);

        return match.Success && DateTime.TryParseExact(match.Groups["start"].Value, StartFormat, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out startedUtc);
    }

    public static bool IsLeftover(string databaseName, bool isInvalid, DateTime nowUtc)
    {
        if (!SweptPrefixes.Any(p => databaseName.StartsWith(p, StringComparison.Ordinal))) return false;

        if (isInvalid) return true;

        return TryParseStarted(databaseName, out var startedUtc) && nowUtc - startedUtc > LeftoverAge;
    }

    /// <summary>Best effort, once per process: a failure to read or drop one database never fails the fixture.</summary>
    public static void SweepLeftoversOnce(string connectionString)
    {
        if (Interlocked.Exchange(ref _swept, 1) == 1) return;

        try
        {
            foreach (var name in ListLeftovers(connectionString)) DropQuietly(connectionString, name);
        }
        catch (NpgsqlException)
        {
        }
    }

    public static void DropQuietly(string connectionString, string databaseName)
    {
        try
        {
            ThrowawayDatabase.Drop(connectionString, databaseName);
        }
        catch (NpgsqlException)
        {
        }
    }

    private static List<string> ListLeftovers(string connectionString)
    {
        var maintenance = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false };

        using var connection = new NpgsqlConnection(maintenance.ConnectionString);
        connection.Open();

        using var command = new NpgsqlCommand("SELECT datname, datconnlimit = -2 FROM pg_database WHERE datname LIKE 'squid\\_%'", connection);
        using var reader = command.ExecuteReader();

        var leftovers = new List<string>();

        while (reader.Read())
        {
            if (IsLeftover(reader.GetString(0), reader.GetBoolean(1), DateTime.UtcNow)) leftovers.Add(reader.GetString(0));
        }

        return leftovers;
    }
}
