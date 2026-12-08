using Npgsql;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// The suite's Postgres session budget. Postgres allows 100 sessions; the suite stays under it by keeping at most
/// <see cref="MaxConcurrentClasses"/> test classes alive at once (<see cref="IntegrationContainers"/>) and disposing each class's container, and
/// with it its pool, when the class is done. Test-only: production pool settings are untouched.
/// </summary>
public static class TestConnectionBudget
{
    public const int ServerMaxConnections = 100;
    public const int MaxConcurrentClasses = 4;

    /// <summary>Allowance per live class. Measured: all four live classes together peak at 22-24 sessions; only the widest racing test (24 tasks) alone approaches this.</summary>
    public const int SessionsPerClass = 20;

    /// <summary>Per-process owner session, create/drop-database sessions, setup probes and the superuser reserve.</summary>
    public const int Headroom = 12;

    public const int WorstCase = MaxConcurrentClasses * SessionsPerClass + Headroom;
}

public static class TestConnectionStrings
{
    /// <summary>Closes the idle sessions of one database's pool now; sessions still in use close when they are returned.</summary>
    public static void ReleaseIdleSessions(string connectionString)
    {
        using var connection = new NpgsqlConnection(connectionString);

        NpgsqlConnection.ClearPool(connection);
    }
}
