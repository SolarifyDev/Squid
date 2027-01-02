using System.ComponentModel.DataAnnotations.Schema;
using System.Diagnostics;
using System.Text.Json;
using FluentValidation;
using Squid.Core.Persistence;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.DeploymentTargets;

public interface IDeploymentTargetAvailabilityScanner : IScopedDependency
{
    Task ScanAsync(int limit, CancellationToken ct = default);

    Task<int> DrainAsync(TimeSpan maxDuration, CancellationToken ct = default);
}

public sealed class DeploymentTargetAvailabilityScanner(ILifetimeScope scope) : IDeploymentTargetAvailabilityScanner
{
    internal const int MaxEventAttempts = 5;

    public async Task ScanAsync(int limit, CancellationToken ct = default)
    {
        for (var i = 0; i < limit; i++)
        {
            if (!await ProcessOneAsync(ct).ConfigureAwait(false))
                return;
        }
    }

    public async Task<int> DrainAsync(TimeSpan maxDuration, CancellationToken ct = default)
    {
        var started = Stopwatch.GetTimestamp();
        var processed = 0;

        while (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(started) < maxDuration)
        {
            if (!await ProcessOneAsync(ct).ConfigureAwait(false))
                break;

            processed++;
        }

        return processed;
    }

    private async Task<bool> ProcessOneAsync(CancellationToken ct)
    {
        await using var deliveryScope = scope.BeginLifetimeScope();
        var db = deliveryScope.Resolve<SquidDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
        var events = await db.Database.SqlQuery<AvailabilityEvent>($"""
            SELECT id, trigger_id, execution_revision, occurred_at, attempts,
                   (evidence_json || jsonb_build_object('eventId', id))::text AS evidence_json
            FROM project_trigger_deployment_target_event
            WHERE next_attempt_at <= now()
            ORDER BY next_attempt_at, id
            LIMIT 1 FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct).ConfigureAwait(false);
        var availability = events.SingleOrDefault();

        if (availability == null) return false;

        try
        {
            var observation = new TriggerObservation(
                DeploymentTargetTriggerConfiguration.MachineBecameAvailable, availability.EvidenceJson, availability.OccurredAt);
            await deliveryScope.Resolve<ProjectTriggerObserver>()
                .ObserveAsync(availability.TriggerId, availability.ExecutionRevision, observation, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is PermissionDeniedException or ValidationException
            or ProjectTriggerConfigurationException or ProjectTriggerNotFoundException or JsonException)
        {
            // Permanent error or authorization denial; delete the event so it cannot retry forever.
            Log.Warning("Deployment target availability event {EventId} discarded due to non-retryable error ({ErrorType})",
                availability.Id, ex.GetType().Name);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var nextAttempts = availability.Attempts + 1;

            if (nextAttempts >= MaxEventAttempts)
            {
                Log.Warning("Deployment target availability event {EventId} exhausted {Attempts} attempts ({ErrorType}); discarding",
                    availability.Id, nextAttempts, ex.GetType().Name);
            }
            else
            {
                Log.Warning("Deployment target availability event {EventId} could not be observed (attempt {Attempt}, {ErrorType})",
                    availability.Id, nextAttempts, ex.GetType().Name);

                var backoffMinutes = Math.Min(60, 5 * nextAttempts);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE project_trigger_deployment_target_event
                    SET attempts = {nextAttempts}, next_attempt_at = now() + make_interval(mins => {backoffMinutes})
                    WHERE id = {availability.Id}
                    """, ct).ConfigureAwait(false);
                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return true;
            }
        }

        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM project_trigger_deployment_target_event WHERE id = {availability.Id}", ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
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
        [Column("attempts")]
        public int Attempts { get; set; }
        [Column("evidence_json")]
        public string EvidenceJson { get; set; }
    }
}
