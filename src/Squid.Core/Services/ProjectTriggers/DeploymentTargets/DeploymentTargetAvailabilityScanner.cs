using System.ComponentModel.DataAnnotations.Schema;
using Squid.Core.Persistence;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.DeploymentTargets;

public interface IDeploymentTargetAvailabilityScanner : IScopedDependency
{
    Task ScanAsync(int limit, CancellationToken ct = default);
}

public sealed class DeploymentTargetAvailabilityScanner(ILifetimeScope scope) : IDeploymentTargetAvailabilityScanner
{
    public async Task ScanAsync(int limit, CancellationToken ct = default)
    {
        for (var i = 0; i < limit; i++)
        {
            await using var deliveryScope = scope.BeginLifetimeScope();
            var db = deliveryScope.Resolve<SquidDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var events = await db.Database.SqlQuery<AvailabilityEvent>($"""
                SELECT id, trigger_id, execution_revision, occurred_at,
                       (evidence_json || jsonb_build_object('eventId', id))::text AS evidence_json
                FROM project_trigger_deployment_target_event
                WHERE next_attempt_at <= now()
                ORDER BY next_attempt_at, id
                LIMIT 1 FOR UPDATE SKIP LOCKED
                """).ToListAsync(ct).ConfigureAwait(false);
            var availability = events.SingleOrDefault();

            if (availability == null) return;

            try
            {
                var observation = new TriggerObservation(
                    DeploymentTargetTriggerConfiguration.MachineBecameAvailable, availability.EvidenceJson, availability.OccurredAt);
                await deliveryScope.Resolve<ProjectTriggerObserver>()
                    .ObserveAsync(availability.TriggerId, availability.ExecutionRevision, observation, ct).ConfigureAwait(false);
            }
            catch (PermissionDeniedException)
            {
                // The observer has already recorded the authorization denial for this source.
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning("Deployment target availability event {EventId} could not be observed ({ErrorType})",
                    availability.Id, ex.GetType().Name);

                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE project_trigger_deployment_target_event SET next_attempt_at = now() + interval '5 minutes'
                    WHERE id = {availability.Id}
                    """, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                continue;
            }

            await db.Database.ExecuteSqlInterpolatedAsync(
                $"DELETE FROM project_trigger_deployment_target_event WHERE id = {availability.Id}", ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class AvailabilityEvent
    {
        [Column("id")]
        public long Id { get; set; }
        [Column("trigger_id")]
        public int TriggerId { get; set; }
        [Column("execution_revision")]
        public int ExecutionRevision { get; set; }
        [Column("occurred_at")]
        public DateTimeOffset OccurredAt { get; set; }
        [Column("evidence_json")]
        public string EvidenceJson { get; set; }
    }
}
