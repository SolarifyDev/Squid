using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Settings.System;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// The sweep against the real server, scoped to databases this test creates under its own random prefix so it never judges anyone else's.
/// The owner session stands in for a concurrent test process that is between classes: it holds no connection to its database at all.
/// </summary>
public sealed class TestDatabaseSweepIntegrationTests : IDisposable
{
    private readonly string _connectionString;
    private readonly string _prefix = $"squid_it_sweepprobe_{Guid.NewGuid().ToString("N")[..6]}_";
    private readonly List<string> _created = [];
    private readonly List<NpgsqlConnection> _sessions = [];

    public TestDatabaseSweepIntegrationTests()
    {
        var configuration = new ConfigurationBuilder().SetBasePath(Directory.GetCurrentDirectory()).AddJsonFile("appsettings.json", false, false).Build();

        _connectionString = new SquidConnectionString(configuration).Value;
    }

    [Fact]
    public void Sweep_DropsOnlyOwnerlessDatabasesPastTheGrace()
    {
        var past = DateTime.UtcNow - TestDatabaseNames.OwnerGrace - TimeSpan.FromMinutes(1);

        var orphan = Create(TestDatabaseNames.Build(_prefix + "orphan", past, "0000aaaa"));
        var owned = Create(TestDatabaseNames.Build(_prefix + "owned", past, "0000bbbb"));
        var fresh = Create(TestDatabaseNames.Build(_prefix + "fresh", DateTime.UtcNow, "0000cccc"));
        var inUse = Create(TestDatabaseNames.Build(_prefix + "inuse", past, "0000dddd"));
        var fixedName = Create(_prefix + "fixed");

        OpenSession(new NpgsqlConnectionStringBuilder(_connectionString) { Database = "postgres", Pooling = false, ApplicationName = TestDatabaseNames.OwnerApplicationName(owned) });
        OpenSession(new NpgsqlConnectionStringBuilder(_connectionString) { Database = inUse, Pooling = false });

        var dropped = TestDatabaseLifetime.SweepLeftovers(_connectionString, _prefix);

        dropped.ShouldBe([orphan], ignoreOrder: true);
        ExistingProbes().ShouldBe([owned, fresh, inUse, fixedName], ignoreOrder: true);
    }

    [Fact]
    public void Claim_ThenDropOwnedPath_LeavesNothing_AndTheClaimedDatabaseIsNeverSweptMeanwhile()
    {
        var name = TestDatabaseNames.ForProcess(_prefix + "claimed");

        TestDatabaseLifetime.Claim(_connectionString, name);
        Create(name);

        TestDatabaseLifetime.SweepLeftovers(_connectionString, _prefix).ShouldBeEmpty("this process's owner session is open");

        TestDatabaseLifetime.Release(name);

        ExistingProbes().ShouldBeEmpty();
    }

    public void Dispose()
    {
        foreach (var session in _sessions) session.Dispose();

        foreach (var name in _created) TestDatabaseLifetime.DropQuietly(_connectionString, name);
    }

    private string Create(string name)
    {
        _created.Add(name);

        using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_connectionString) { Database = "postgres", Pooling = false }.ConnectionString);
        connection.Open();

        using var command = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection);
        command.ExecuteNonQuery();

        return name;
    }

    private void OpenSession(NpgsqlConnectionStringBuilder builder)
    {
        var connection = new NpgsqlConnection(builder.ConnectionString);
        _sessions.Add(connection);
        connection.Open();
    }

    private List<string> ExistingProbes()
    {
        using var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_connectionString) { Database = "postgres", Pooling = false }.ConnectionString);
        connection.Open();

        using var command = new NpgsqlCommand("SELECT datname FROM pg_database WHERE starts_with(datname, @prefix)", connection);
        command.Parameters.AddWithValue("prefix", _prefix);

        using var reader = command.ExecuteReader();

        var names = new List<string>();

        while (reader.Read()) names.Add(reader.GetString(0));

        return names;
    }
}
