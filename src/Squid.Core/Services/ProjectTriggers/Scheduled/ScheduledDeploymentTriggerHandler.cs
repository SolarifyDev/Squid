using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Scheduled;

public sealed class ScheduledDeploymentTriggerHandler(
    ITriggerActionDataProvider data, ITriggerDeploymentHistory history, ITriggerReleasePackageResolver packages)
    : IProjectTriggerHandler, IProjectTriggerPollingSource, IProjectTriggerWriteValidator
{
    internal const string ScheduleSourceKey = "schedule";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowOutOfOrderMetadataProperties = true, // jsonb can reorder the schedule discriminator.
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter<DayOfWeek>() }
    };

    public string TriggerType => ProjectTriggerTypes.Scheduled;
    public string SourceKey => ScheduleSourceKey;
    public TimeSpan GetAdditionalReadBudget(ProjectTriggerDefinition definition) =>
        definition.ActionType == ProjectTriggerActions.DeployNewRelease ? TimeSpan.FromSeconds(70) : TimeSpan.Zero;
    public IReadOnlyList<string> ActionTypes { get; } =
    [
        ProjectTriggerActions.DeployLatestRelease, ProjectTriggerActions.DeployNewRelease,
        ProjectTriggerActions.DeployLatestReleaseToEnvironment
    ];

    public async Task<TriggerResourceScope> ValidateAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        var config = ReadConfiguration(definition.ConfigurationJson);
        _ = new ScheduledDeploymentClock(config);

        if (config.DestinationEnvironmentId <= 0 || config.ChannelId is <= 0)
            throw new ProjectTriggerConfigurationException("Select a destination environment and a valid channel.");

        switch (definition.ActionType)
        {
            case ProjectTriggerActions.DeployLatestRelease when config.SourceEnvironmentId is > 0 && config.UseDefaultReleaseVersioning == null:
                break;
            case ProjectTriggerActions.DeployNewRelease when config.ChannelId.HasValue
                && config.SourceEnvironmentId == null && config.ShouldRedeploy == null:
                if (!await data.IsFirstPhaseEnvironmentAsync(definition.SpaceId, definition.ProjectId,
                        config.ChannelId.Value, config.DestinationEnvironmentId, ct).ConfigureAwait(false))
                    throw new ProjectTriggerConfigurationException("Select an environment in the first phase of the channel lifecycle.");
                break;
            case ProjectTriggerActions.DeployLatestReleaseToEnvironment when config.ChannelId.HasValue && config.SourceEnvironmentId == null && config.UseDefaultReleaseVersioning == null:
                if (!await data.IsFirstPhaseEnvironmentAsync(definition.SpaceId, definition.ProjectId,
                        config.ChannelId.Value, config.DestinationEnvironmentId, ct).ConfigureAwait(false))
                    throw new ProjectTriggerConfigurationException("Select an environment in the first phase of the channel lifecycle.");
                break;
            default:
                throw new ProjectTriggerConfigurationException("Invalid parameters for this scheduled deployment action.");
        }

        return new TriggerResourceScope(
            config.ChannelId,
            config.SourceEnvironmentId,
            config.DestinationEnvironmentId,
            RequiresReleaseView: definition.ActionType == ProjectTriggerActions.DeployLatestReleaseToEnvironment,
            RequiresDestinationHistoryRead: definition.ActionType is ProjectTriggerActions.DeployLatestRelease or ProjectTriggerActions.DeployLatestReleaseToEnvironment
                && config.ShouldRedeploy != true);
    }

    public async Task ValidateForWriteAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        if (definition.ActionType != ProjectTriggerActions.DeployNewRelease) return;

        var config = ReadConfiguration(definition.ConfigurationJson);

        try
        {
            await packages.LoadInputsAsync(definition, new TriggerActionPlan { ChannelId = config.ChannelId }, ct).ConfigureAwait(false);
        }
        catch (TriggerActionRejectedException ex)
        {
            throw new ProjectTriggerConfigurationException(ex.Message);
        }
    }

    public TriggerResourceScope TryExtractScope(ProjectTriggerDefinition definition)
    {
        try
        {
            var config = ReadConfiguration(definition.ConfigurationJson);

            return new TriggerResourceScope(
                ChannelId: config.ChannelId is > 0 ? config.ChannelId : null,
                SourceEnvironmentId: config.SourceEnvironmentId is > 0 ? config.SourceEnvironmentId : null,
                DestinationEnvironmentId: config.DestinationEnvironmentId > 0 ? config.DestinationEnvironmentId : null,
                RequiresReleaseView: definition.ActionType == ProjectTriggerActions.DeployLatestReleaseToEnvironment,
                RequiresDestinationHistoryRead: definition.ActionType is ProjectTriggerActions.DeployLatestRelease or ProjectTriggerActions.DeployLatestReleaseToEnvironment
                    && config.ShouldRedeploy != true);
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public ProjectTriggerState CreateInitialState(ProjectTrigger trigger)
    {
        if (trigger.IsDisabled) return null;

        // A rename before the first scan must not move the new schedule's start.
        var start = trigger.LastModifiedDate;
        var config = ReadConfiguration(trigger.ConfigurationJson);

        return new ProjectTriggerState
        {
            TriggerId = trigger.Id,
            SourceKey = ScheduleSourceKey,
            Cursor = start.ToString("O", CultureInfo.InvariantCulture),
            NextDueAt = new ScheduledDeploymentClock(config).Next(start)
        };
    }

    public DateTimeOffset? ResolveInitialWindowStart(ProjectTrigger trigger, ProjectTriggerState state)
    {
        if (state?.Cursor != null) return null;

        return trigger.ExecutionRevision == 1 ? trigger.CreatedDate : trigger.LastModifiedDate;
    }

    public void EnrichHistoryItem(ProjectTriggerRunDto model, string evidenceJson, string actionPlanJson)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(evidenceJson))
            {
                using var evidence = JsonDocument.Parse(evidenceJson);
                if (evidence.RootElement.ValueKind == JsonValueKind.Object && evidence.RootElement.TryGetProperty("scheduledAt", out var at)
                    && at.ValueKind == JsonValueKind.String && at.TryGetDateTimeOffset(out var scheduledAt))
                    model.ScheduledAt = scheduledAt;
            }

            if (string.IsNullOrWhiteSpace(actionPlanJson)) return;
            var plan = JsonSerializer.Deserialize<TriggerActionPlan>(actionPlanJson);
            if (plan == null) return;

            model.EnvironmentId = plan.EnvironmentId;
            model.BaselineDeploymentId = plan.BaselineDeploymentId;
        }
        catch (JsonException)
        {
            // The rest of the history row remains available if its old payload cannot be parsed.
        }
    }

    public async Task<TriggerPreExecutionResult> PrepareExecutionAsync(
        ProjectTriggerDefinition definition, ProjectTriggerRun run, TriggerActionPlan plan, CancellationToken ct)
    {
        if (definition.ActionType is not (ProjectTriggerActions.DeployLatestRelease or ProjectTriggerActions.DeployLatestReleaseToEnvironment))
            return null;

        var config = ReadConfiguration(definition.ConfigurationJson);
        var reason = await DestinationSkipReasonAsync(definition, config, plan, ct).ConfigureAwait(false);

        return reason != null ? TriggerPreExecutionResult.Skip(reason) : null;
    }

    internal static ScheduledDeploymentTriggerConfiguration ReadConfiguration(string json)
    {
        ProjectTriggerConfiguration.Validate(json);
        try
        {
            return JsonSerializer.Deserialize<ScheduledDeploymentTriggerConfiguration>(json, Options);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new ProjectTriggerConfigurationException("Invalid scheduled deployment configuration.");
        }
    }

    public Task<TriggerObservation> PollAsync(ProjectTriggerDefinition definition, string cursor, DateTimeOffset now, CancellationToken ct)
        => Task.FromResult(new TriggerObservation(SourceKey, "{}", now));

    public async Task<TriggerEvaluation> EvaluateAsync(
        ProjectTriggerDefinition definition, TriggerObservation observation, string cursor, CancellationToken ct)
    {
        if (observation.SourceKey != SourceKey) throw new ArgumentException("Unexpected schedule source.");

        var config = ReadConfiguration(definition.ConfigurationJson);
        var clock = new ScheduledDeploymentClock(config);
        var now = observation.ObservedAt.ToUniversalTime();
        var start = cursor == null ? observation.WindowStart ?? now
            : DateTimeOffset.ParseExact(cursor, "O", CultureInfo.InvariantCulture);
        var due = clock.Next(start);
        if (due == null || due > now)
            return new TriggerEvaluation(start.ToString("O", CultureInfo.InvariantCulture), [], "Schedule checked.", due);

        var firstDue = due.Value;
        // Preserve seconds within normal minute scans. After an outage resume with the latest missed occurrence.
        if (now - firstDue >= TimeSpan.FromMinutes(2))
            due = LatestDue(clock, firstDue, now);

        var coalesced = due > firstDue;
        var (plan, reason) = await SelectActionAsync(definition, config, ct).ConfigureAwait(false);
        var occurrences = new List<TriggerOccurrence>();
        const int maxOccurrencesPerScan = 8;
        do
        {
            var scheduledAt = due.Value;
            var evidence = JsonSerializer.Serialize(new { scheduledAt, firstDue });
            occurrences.Add(new TriggerOccurrence(FormattableString.Invariant($"schedule:{scheduledAt:O}"), evidence, plan, reason));
            due = clock.Next(scheduledAt);
        } while (due <= now && occurrences.Count < maxOccurrencesPerScan);

        if (due <= now)
        {
            var latest = LatestDue(clock, due.Value, now);
            var evidence = JsonSerializer.Serialize(new { scheduledAt = latest, firstDue });
            occurrences.Add(new TriggerOccurrence(FormattableString.Invariant($"schedule:{latest:O}"), evidence, plan, reason));
            due = clock.Next(latest);
            coalesced = true;
        }

        return new TriggerEvaluation(now.ToString("O", CultureInfo.InvariantCulture), occurrences,
            coalesced ? "Missed schedules were combined at the latest due time." : reason ?? "Scheduled deployment is due.", due);
    }

    // Find the last due slot without iterating every second of a prolonged outage.
    private static DateTimeOffset LatestDue(ScheduledDeploymentClock clock, DateTimeOffset first, DateTimeOffset now)
    {
        var last = first;
        var upper = now.ToUnixTimeSeconds();
        while (last.ToUnixTimeSeconds() < upper)
        {
            var middle = last.ToUnixTimeSeconds() + (upper - last.ToUnixTimeSeconds()) / 2;
            var next = clock.Next(DateTimeOffset.FromUnixTimeSeconds(middle));
            if (next <= now) last = next.Value;
            else upper = middle;
        }
        return last;
    }

    private async Task<(TriggerActionPlan Plan, string Reason)> SelectActionAsync(
        ProjectTriggerDefinition definition, ScheduledDeploymentTriggerConfiguration config, CancellationToken ct)
    {
        var plan = new TriggerActionPlan
        {
            ChannelId = config.ChannelId, EnvironmentId = config.DestinationEnvironmentId, SourceEnvironmentId = config.SourceEnvironmentId
        };

        if (definition.ActionType == ProjectTriggerActions.DeployNewRelease)
        {
            try
            {
                await packages.PrepareAsync(definition, plan, ct).ConfigureAwait(false);
                return (plan, null);
            }
            catch (TriggerActionRejectedException ex)
            {
                return (null, ex.Message);
            }
        }

        if (definition.ActionType == ProjectTriggerActions.DeployLatestRelease)
        {
            var baseline = await history.FindLatestSuccessfulAsync(definition.SpaceId, definition.ProjectId,
                config.SourceEnvironmentId.Value, config.ChannelId, ct).ConfigureAwait(false);
            if (baseline == null) return (null, "No successful deployment in the source environment.");

            plan.ChannelId = baseline.ChannelId;
            plan.ReleaseId = baseline.ReleaseId;
            plan.BaselineDeploymentId = baseline.DeploymentId;
        }
        else
        {
            plan.ReleaseId = await data.GetLatestReleaseIdAsync(definition.SpaceId, definition.ProjectId,
                config.ChannelId.Value, ct).ConfigureAwait(false);
            if (plan.ReleaseId == null) return (null, "The channel has no releases.");
        }

        var reason = await DestinationSkipReasonAsync(definition, config, plan, ct).ConfigureAwait(false);
        return reason == null ? (plan, null) : (null, reason);
    }

    internal async Task<string> DestinationSkipReasonAsync(ProjectTriggerDefinition definition,
        ScheduledDeploymentTriggerConfiguration config, TriggerActionPlan plan, CancellationToken ct)
    {
        if (plan.ReleaseId is > 0 && await data.HasActiveDeploymentAsync(
                definition.SpaceId, definition.ProjectId, config.DestinationEnvironmentId, plan.ReleaseId.Value, ct).ConfigureAwait(false))
            return "A deployment of this release to the destination environment is already active.";

        if (config.ShouldRedeploy == true) return null;

        var current = await history.FindLatestSuccessfulAsync(definition.SpaceId, definition.ProjectId,
            config.DestinationEnvironmentId, null, ct).ConfigureAwait(false);
        return current?.ReleaseId == plan.ReleaseId ? "The destination environment already has this release." : null;
    }
}
