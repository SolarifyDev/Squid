using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.IntegrationTests.Base;

namespace Squid.IntegrationTests.Helpers;

/// <summary>Pins the connection-budget rules that keep the suite under Postgres's 100 sessions (see <see cref="TestConnectionBudget"/>).</summary>
public class TestConnectionStringsTests
{
    private static readonly string LiveBase = new ConfigurationBuilder().SetBasePath(Directory.GetCurrentDirectory()).AddJsonFile("appsettings.json", false, false).Build()["SquidStore:ConnectionString"];

    [Fact]
    public void Budget_WorstCaseSessions_StaysWellUnderPostgresDefaultLimit()
    {
        TestConnectionBudget.WorstCase.ShouldBeLessThanOrEqualTo(TestConnectionBudget.ServerMaxConnections - 2);
    }

    [Fact]
    public void ContainerCache_IsReachable_SoReleasedContainersAreForgotten()
    {
        IntegrationContainers.ContainerCacheIsReachable.ShouldBeTrue("TestBase.Containers was renamed or retyped; IntegrationContainers must follow");
    }

    [Fact]
    public void EveryIntegrationDatabaseClass_TakesPartInTheClassGate()
    {
        var offenders = typeof(TestBase).Assembly.GetTypes()
            .Where(t => t.IsClass && !t.IsAbstract && t != typeof(TestBase) && typeof(TestBase).IsAssignableFrom(t) && !IsGated(t))
            .Select(t => t.FullName)
            .ToList();

        offenders.ShouldBeEmpty("derive from IntegrationTestBase<TheClass>, not TestBase, or the class escapes the connection budget");
    }

    [Fact]
    public void ReleaseIdleSessions_ClosesTheSessionsAPooledConnectionLeftBehind()
    {
        var application = "squid_it_pool_release_" + Guid.NewGuid().ToString("N");
        var pooled = new NpgsqlConnectionStringBuilder(LiveBase) { Database = "postgres", ApplicationName = application, Pooling = true }.ConnectionString;

        using (var connection = new NpgsqlConnection(pooled))
        {
            connection.Open();
        }

        SessionsOf(application).ShouldBe(1, "closing a pooled connection parks the session");

        TestConnectionStrings.ReleaseIdleSessions(pooled);

        SessionsOf(application).ShouldBe(0);
    }

    private static bool IsGated(Type type)
    {
        for (var current = type.BaseType; current != null; current = current.BaseType)
            if (current.IsGenericType && current.GetGenericTypeDefinition() == typeof(IntegrationTestBase<>)) return true;

        return false;
    }

    private static long SessionsOf(string application)
    {
        var maintenance = new NpgsqlConnectionStringBuilder(LiveBase) { Database = "postgres", Pooling = false }.ConnectionString;

        using var connection = new NpgsqlConnection(maintenance);
        connection.Open();

        using var command = new NpgsqlCommand("SELECT count(*) FROM pg_stat_activity WHERE application_name = @application", connection);
        command.Parameters.AddWithValue("application", application);

        return (long)command.ExecuteScalar();
    }
}
