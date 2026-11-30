using Npgsql;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// Owns the databases a test process creates. <see cref="Claim"/> opens the process's owner session (a session to <c>postgres</c> with
/// <see cref="TestDatabaseNames.ProcessOwnerApplicationName"/>) before the first database exists and records the database; the test framework
/// (<c>SquidTestFramework</c>) calls <see cref="DropOwned"/> before it reports the assembly finished, so the drop completes inside the run instead
/// of racing the test host's shutdown. ProcessExit is only the fallback for a host that ends without finishing the assembly. The sweep drops
/// what crashed runs left behind, judged by <see cref="TestDatabaseNames.IsLeftover"/>. No cleanup failure ever fails a test run.
/// </summary>
public static class TestDatabaseLifetime
{
    private const string AllTestDatabases = "squid_";

    private static readonly object Gate = new();

    private static readonly Dictionary<string, string> Owned = new();

    private static NpgsqlConnection _owner;

    private static int _swept;

    static TestDatabaseLifetime() => AppDomain.CurrentDomain.ProcessExit += (_, _) => DropOwned();

    /// <summary>Call before creating <paramref name="databaseName"/>: a database must never exist without its owner session.</summary>
    public static void Claim(string connectionString, string databaseName)
    {
        lock (Gate)
        {
            _owner ??= OpenOwnerSession(connectionString);
            Owned[databaseName] = connectionString;
        }
    }

    /// <summary>Drops one claimed database now, e.g. when its class fixture is disposed.</summary>
    public static void Release(string databaseName)
    {
        if (databaseName == null) return;

        string connectionString;

        lock (Gate)
        {
            if (!Owned.Remove(databaseName, out connectionString)) return;
        }

        DropQuietly(connectionString, databaseName);
    }

    public static void DropOwned()
    {
        var owned = TakeOwned();

        NpgsqlConnection.ClearAllPools();

        foreach (var (databaseName, connectionString) in owned) DropQuietly(connectionString, databaseName);

        CloseOwnerSessionIfNothingOwned();
    }

    /// <summary>Best effort, once per process.</summary>
    public static void SweepLeftoversOnce(string connectionString)
    {
        if (Interlocked.Exchange(ref _swept, 1) == 1) return;

        SweepLeftovers(connectionString, AllTestDatabases);
    }

    /// <summary>Drops the leftovers among databases whose name starts with <paramref name="namePrefix"/>; returns their names.</summary>
    public static List<string> SweepLeftovers(string connectionString, string namePrefix)
    {
        try
        {
            var leftovers = FindLeftovers(connectionString, namePrefix);

            foreach (var name in leftovers) DropQuietly(connectionString, name);

            return leftovers;
        }
        catch (Exception ex)
        {
            Report($"sweep failed: {ex.Message}");
            return [];
        }
    }

    public static void DropQuietly(string connectionString, string databaseName)
    {
        try
        {
            ThrowawayDatabase.Drop(connectionString, databaseName);
        }
        catch (Exception ex)
        {
            Report($"could not drop {databaseName}: {ex.Message}");
        }
    }

    private static NpgsqlConnection OpenOwnerSession(string connectionString)
    {
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false, ApplicationName = TestDatabaseNames.ProcessOwnerApplicationName };

        var connection = new NpgsqlConnection(builder.ConnectionString);
        connection.Open();

        return connection;
    }

    private static List<KeyValuePair<string, string>> TakeOwned()
    {
        lock (Gate)
        {
            var owned = Owned.ToList();
            Owned.Clear();
            return owned;
        }
    }

    private static void CloseOwnerSessionIfNothingOwned()
    {
        lock (Gate)
        {
            if (Owned.Count > 0) return;

            _owner?.Dispose();
            _owner = null;
        }
    }

    /// <summary>Databases are read before sessions: an owner session opens before its database is created, so a database seen here has its owner seen below.</summary>
    private static List<string> FindLeftovers(string connectionString, string namePrefix)
    {
        using var connection = OpenMaintenance(connectionString);

        var databases = ReadDatabases(connection, namePrefix);
        var (connected, applications) = ReadSessions(connection);
        var now = DateTime.UtcNow;

        return databases.Where(d => TestDatabaseNames.IsLeftover(d.Name, d.IsInvalid, connected.Contains(d.Name), applications.Contains(TestDatabaseNames.OwnerApplicationName(d.Name) ?? string.Empty), now)).Select(d => d.Name).ToList();
    }

    private static NpgsqlConnection OpenMaintenance(string connectionString)
    {
        var maintenance = new NpgsqlConnectionStringBuilder(connectionString) { Database = "postgres", Pooling = false };

        var connection = new NpgsqlConnection(maintenance.ConnectionString);
        connection.Open();

        return connection;
    }

    private static List<(string Name, bool IsInvalid)> ReadDatabases(NpgsqlConnection connection, string namePrefix)
    {
        using var command = new NpgsqlCommand("SELECT datname, datconnlimit = -2 FROM pg_database WHERE starts_with(datname, @prefix)", connection);
        command.Parameters.AddWithValue("prefix", namePrefix);

        using var reader = command.ExecuteReader();

        var databases = new List<(string, bool)>();

        while (reader.Read()) databases.Add((reader.GetString(0), reader.GetBoolean(1)));

        return databases;
    }

    /// <summary>The databases other sessions are connected to, and those sessions' application names.</summary>
    private static (HashSet<string> Connected, HashSet<string> Applications) ReadSessions(NpgsqlConnection connection)
    {
        using var command = new NpgsqlCommand("SELECT datname, application_name FROM pg_stat_activity WHERE pid <> pg_backend_pid()", connection);
        using var reader = command.ExecuteReader();

        var connected = new HashSet<string>(StringComparer.Ordinal);
        var applications = new HashSet<string>(StringComparer.Ordinal);

        while (reader.Read())
        {
            if (!reader.IsDBNull(0)) connected.Add(reader.GetString(0));
            if (!reader.IsDBNull(1)) applications.Add(reader.GetString(1));
        }

        return (connected, applications);
    }

    private static void Report(string message) => Console.Error.WriteLine($"[test databases] {message}");
}
