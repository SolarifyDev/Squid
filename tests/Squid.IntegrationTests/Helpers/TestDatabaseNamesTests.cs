namespace Squid.IntegrationTests.Helpers;

/// <summary>Pure unit tests of the test-database name builder and the sweep's orphan decision (no database involved).</summary>
public class TestDatabaseNamesTests
{
    private static readonly DateTime Started = new(2026, 11, 30, 8, 15, 42, DateTimeKind.Utc);

    private const string Owned = "squid_it_x_20261130081542_a1b2c3d4";

    [Theory]
    [InlineData("squid_it_team_data_provider", "squid_it_team_data_provider_20261130081542_a1b2c3d4")]
    [InlineData("Squid_E2E_ApiAuthenticationE2ETests", "squid_e2e_apiauthenticatione2etests_20261130081542_a1b2c3d4")]
    [InlineData("squid_e2e_a_class_name_that_is_far_too_long_for_postgres_identifiers", "squid_e2e_a_class_name_that_is_far_too_20261130081542_a1b2c3d4")]
    [InlineData("squid_e2e_cut_lands_on_an_underscore____xxxxxxxxxxxxxxxxxx", "squid_e2e_cut_lands_on_an_underscore_20261130081542_a1b2c3d4")]
    public void Build_KeepsTheWholeSuffix_AndTruncatesOnlyTheLogicalName(string logicalName, string expected)
    {
        var name = TestDatabaseNames.Build(logicalName, Started, "a1b2c3d4");

        name.ShouldBe(expected);
        name.Length.ShouldBeLessThanOrEqualTo(TestDatabaseNames.MaxLength);
    }

    [Fact]
    public void ForProcess_IsStableWithinAProcess_KeepsThePrefix_AndCarriesAParseableStartTimeAndOwner()
    {
        var first = TestDatabaseNames.ForProcess("squid_it_sample");
        var second = TestDatabaseNames.ForProcess("squid_it_sample");

        second.ShouldBe(first, "every class instance of one process must reach the same database");
        first.ShouldStartWith("squid_it_sample_");
        TestDatabaseNames.TryParseStarted(first, out var started).ShouldBeTrue();
        (DateTime.UtcNow - started).ShouldBeLessThan(TimeSpan.FromHours(1));
        TestDatabaseNames.OwnerApplicationName(first).ShouldBe(TestDatabaseNames.ProcessOwnerApplicationName, "the sweep finds this process's owner session through the name");
        TestDatabaseNames.OwnerApplicationName(TestDatabaseNames.ForProcess("squid_e2e_other")).ShouldBe(TestDatabaseNames.ProcessOwnerApplicationName, "one owner session covers every database of the process");
    }

    [Fact]
    public void Build_DiffersBetweenProcesses_ThroughTheToken()
    {
        TestDatabaseNames.Build("squid_it_sample", Started, "a1b2c3d4").ShouldNotBe(TestDatabaseNames.Build("squid_it_sample", Started, "e5f6a7b8"));
    }

    [Theory]
    [InlineData(Owned, "squid-test-owner_20261130081542_a1b2c3d4")]
    [InlineData("squid_e2e_a_class_name_that_is_far_too_20261130081542_a1b2c3d4", "squid-test-owner_20261130081542_a1b2c3d4")]
    [InlineData("squid_it_x_20261130081542_a1b2c3", null)]                     // earlier format: written by a run without an owner session
    [InlineData("squid_it_x", null)]
    public void OwnerApplicationName_ComesFromTheSuffix_FitsPostgresLimit(string name, string expected)
    {
        var owner = TestDatabaseNames.OwnerApplicationName(name);

        owner.ShouldBe(expected);
        (owner?.Length ?? 0).ShouldBeLessThanOrEqualTo(63, "application_name is truncated beyond 63 bytes; a truncated owner name would never match");
    }

    [Theory]
    [InlineData(Owned, true, 2026, 11, 30, 8, 15, 42)]
    [InlineData("squid_it_x_20261130081542_a1b2c3", true, 2026, 11, 30, 8, 15, 42)]
    [InlineData("squid_it_x", false, 1, 1, 1, 0, 0, 0)]
    [InlineData("squid_it_x_2026113008154_a1b2c3", false, 1, 1, 1, 0, 0, 0)]
    [InlineData("squid_it_x_20261130081542_A1B2C3", false, 1, 1, 1, 0, 0, 0)]
    [InlineData("squid_it_x_20261130081542_a1b2c3d", false, 1, 1, 1, 0, 0, 0)]
    public void TryParseStarted_ReadsTheSuffixOnly(string name, bool parsed, int year, int month, int day, int hour, int minute, int second)
    {
        TestDatabaseNames.TryParseStarted(name, out var started).ShouldBe(parsed);

        if (parsed) started.ShouldBe(new DateTime(year, month, day, hour, minute, second, DateTimeKind.Utc));
    }

    [Theory]
    // Owned format: liveness decides, age only past the grace.
    [InlineData(Owned, false, false, false, 10, true)]                            // owner gone, nothing connected, past grace → orphan
    [InlineData(Owned, false, false, true, 10, false)]                            // owner alive (run between classes, zero connections) → kept
    [InlineData(Owned, false, false, true, 60 * 24 * 7, false)]                   // owner alive keeps it at any age (a long run)
    [InlineData(Owned, false, false, false, 1, false)]                            // within the grace → kept
    [InlineData(Owned, false, true, false, 10, false)]                            // someone is connected, owner gone → kept for now
    [InlineData(Owned, false, true, false, 60 * 13, true)]                        // … but not past the leftover age, so nothing lingers unbounded
    [InlineData(Owned, true, true, true, 0, true)]                                // invalid (interrupted DROP) → always dropped
    [InlineData("squid_e2e_x_20261130081542_a1b2c3d4", false, false, false, 10, true)]
    [InlineData("squid_test_x_20261130081542_a1b2c3d4", false, false, false, 10, true)]
    // Earlier format (no owner session): the age-only rule.
    [InlineData("squid_it_x_20261130081542_a1b2c3", false, false, false, 60 * 11, false)]
    [InlineData("squid_it_x_20261130081542_a1b2c3", false, false, false, 60 * 13, true)]
    // Never touched: fixed names of the old scheme, other prefixes.
    [InlineData("squid_e2e_apiauthenticatione2etests", false, false, false, 60 * 1000, false)]
    [InlineData("squid_e2e_apiauthenticatione2etests", true, false, false, 0, true)]      // unless Postgres marks it invalid
    [InlineData("squid_setup_it_x_20261130081542_a1b2c3d4", true, false, false, 60 * 1000, false)]
    [InlineData("squid", true, false, false, 60 * 1000, false)]
    public void IsLeftover_DecidesByOwnerAndSessions_AfterTheGrace(string name, bool invalid, bool hasSessions, bool hasOwner, int minutesLater, bool expected)
    {
        TestDatabaseNames.IsLeftover(name, invalid, hasSessions, hasOwner, Started.AddMinutes(minutesLater)).ShouldBe(expected);
    }

    [Fact]
    public void Grace_IsMinutesNotHours()
    {
        TestDatabaseNames.OwnerGrace.ShouldBe(TimeSpan.FromMinutes(2));
    }
}
