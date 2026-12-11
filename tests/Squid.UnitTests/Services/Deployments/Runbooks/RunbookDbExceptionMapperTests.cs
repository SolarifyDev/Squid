using Npgsql;
using Squid.Core.Persistence.EntityConfigurations;
using Squid.Core.Services.Deployments.Runbooks;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookDbExceptionMapperTests
{
    [Fact]
    public void IsNameConflict_MatchesUniqueNormalizedNameConstraint()
    {
        var ex = PostgresException("23505", "ux_runbook_project_normalized_name");
        RunbookDbExceptionMapper.IsNameConflict(new Exception("wrapped", ex)).ShouldBeTrue();
        RunbookDbExceptionMapper.IsNameConflict(PostgresException("23505", "other_constraint")).ShouldBeFalse();
        RunbookDbExceptionMapper.IsNameConflict(new InvalidOperationException("boom")).ShouldBeFalse();
    }

    [Fact]
    public void IsPublicationRace_MatchesSerializationVersionAndFkConflicts()
    {
        RunbookDbExceptionMapper.IsPublicationRace(PostgresException("40001", null)).ShouldBeTrue();
        RunbookDbExceptionMapper.IsPublicationRace(PostgresException("23505", "uq_runbook_snapshot_version")).ShouldBeTrue();
        RunbookDbExceptionMapper.IsPublicationRace(PostgresException("23503", "fk_runbook_snapshot_runbook")).ShouldBeTrue();
        RunbookDbExceptionMapper.IsPublicationRace(PostgresException("23505", "ux_runbook_project_normalized_name")).ShouldBeFalse();
    }

    [Fact]
    public void IsIdempotencyConflict_MatchesRunIdempotencyIndex()
    {
        RunbookDbExceptionMapper.IsIdempotencyConflict(
            PostgresException("23505", RunbookRunConfiguration.IdempotencyIndexName)).ShouldBeTrue();
        RunbookDbExceptionMapper.IsIdempotencyConflict(
            PostgresException("23505", "other_index")).ShouldBeFalse();
    }

    private static PostgresException PostgresException(string sqlState, string constraintName) =>
        new("db error", "ERROR", "ERROR", sqlState, constraintName: constraintName);
}
