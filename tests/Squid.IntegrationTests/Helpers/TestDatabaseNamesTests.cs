namespace Squid.IntegrationTests.Helpers;

/// <summary>Pure unit tests of the test-database name builder (no database involved).</summary>
public class TestDatabaseNamesTests
{
    private static readonly DateTime Started = new(2026, 11, 30, 8, 15, 42, DateTimeKind.Utc);

    [Theory]
    [InlineData("squid_it_team_data_provider", "squid_it_team_data_provider_20261130081542_a1b2c3")]
    [InlineData("Squid_E2E_ApiAuthenticationE2ETests", "squid_e2e_apiauthenticatione2etests_20261130081542_a1b2c3")]
    [InlineData("squid_e2e_a_class_name_that_is_far_too_long_for_postgres_identifiers", "squid_e2e_a_class_name_that_is_far_too_lo_20261130081542_a1b2c3")]
    [InlineData("squid_e2e_cut_lands_on_an_underscore______xxxxxxxxxxxxxxxxxx", "squid_e2e_cut_lands_on_an_underscore_20261130081542_a1b2c3")]
    public void Build_KeepsTheWholeSuffix_AndTruncatesOnlyTheLogicalName(string logicalName, string expected)
    {
        var name = TestDatabaseNames.Build(logicalName, Started, "a1b2c3");

        name.ShouldBe(expected);
        name.Length.ShouldBeLessThanOrEqualTo(TestDatabaseNames.MaxLength);
    }

    [Fact]
    public void ForProcess_IsStableWithinAProcess_KeepsThePrefix_AndCarriesAParseableStartTime()
    {
        var first = TestDatabaseNames.ForProcess("squid_it_sample");
        var second = TestDatabaseNames.ForProcess("squid_it_sample");

        second.ShouldBe(first, "every class instance of one process must reach the same database");
        first.ShouldStartWith("squid_it_sample_");
        TestDatabaseNames.TryParseStarted(first, out var started).ShouldBeTrue();
        (DateTime.UtcNow - started).ShouldBeLessThan(TimeSpan.FromHours(1));
    }

    [Fact]
    public void Build_DiffersBetweenProcesses_ThroughTheToken()
    {
        TestDatabaseNames.Build("squid_it_sample", Started, "a1b2c3").ShouldNotBe(TestDatabaseNames.Build("squid_it_sample", Started, "d4e5f6"));
    }

    [Theory]
    [InlineData("squid_it_x_20261130081542_a1b2c3", true, 2026, 11, 30, 8, 15, 42)]
    [InlineData("squid_it_x", false, 1, 1, 1, 0, 0, 0)]
    [InlineData("squid_it_x_2026113008154_a1b2c3", false, 1, 1, 1, 0, 0, 0)]
    [InlineData("squid_it_x_20261130081542_A1B2C3", false, 1, 1, 1, 0, 0, 0)]
    public void TryParseStarted_ReadsTheSuffixOnly(string name, bool parsed, int year, int month, int day, int hour, int minute, int second)
    {
        TestDatabaseNames.TryParseStarted(name, out var started).ShouldBe(parsed);

        if (parsed) started.ShouldBe(new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc));
    }

    [Theory]
    [InlineData("squid_it_x_20261130081542_a1b2c3", false, 11, false)]                // a run started 11h ago is still in progress
    [InlineData("squid_it_x_20261130081542_a1b2c3", false, 13, true)]                 // older than the leftover age
    [InlineData("squid_e2e_x_20261130081542_a1b2c3", false, 13, true)]
    [InlineData("squid_test_deployment_20261130081542_a1b2c3", false, 13, true)]
    [InlineData("squid_e2e_apiauthenticatione2etests", false, 1000, false)]          // a fixed name of the old scheme: unknown age, never swept
    [InlineData("squid_e2e_apiauthenticatione2etests", true, 0, true)]               // unless Postgres marks it invalid (interrupted DROP)
    [InlineData("squid_setup_it_x_20261130081542_a1b2c3", true, 1000, false)]        // other prefixes are never touched
    [InlineData("squid", true, 1000, false)]
    public void IsLeftover_OnlyOldOrInvalidDatabasesOfTheTestPrefixes(string name, bool invalid, int hoursLater, bool expected)
    {
        TestDatabaseNames.IsLeftover(name, invalid, Started.AddHours(hoursLater)).ShouldBe(expected);
    }
}
