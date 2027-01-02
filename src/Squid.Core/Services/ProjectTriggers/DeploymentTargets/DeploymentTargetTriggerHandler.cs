using System.Text.Json;
using FluentValidation;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Identity;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Enums;
using Squid.Message.Json;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.DeploymentTargets;

public sealed class DeploymentTargetTriggerHandler(
    IProjectTriggerAccess access,
    ICurrentUser currentUser,
    IDeploymentTargetAutoDeploy autoDeploy) : IProjectTriggerHandler
{
    public string TriggerType => ProjectTriggerTypes.DeploymentTarget;
    public IReadOnlyList<string> ActionTypes { get; } = [ProjectTriggerActions.AutoDeploy];

    public Task<TriggerResourceScope> ValidateAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        var configuration = ReadConfiguration(definition.ConfigurationJson);

        return Task.FromResult(BuildScope(configuration));
    }

    public TriggerResourceScope TryExtractScope(ProjectTriggerDefinition definition)
    {
        try
        {
            return BuildScope(ReadConfiguration(definition.ConfigurationJson));
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    private static TriggerResourceScope BuildScope(DeploymentTargetTriggerConfiguration configuration) =>
        new(
            DestinationEnvironmentIds: configuration.EnvironmentIds,
            AllDestinationEnvironments: configuration.EnvironmentIds.Length == 0,
            RequiresDestinationHistoryRead: true,
            RequiresUntenantedProject: true);

    public void EnrichHistoryItem(ProjectTriggerRunDto model, string evidenceJson, string actionPlanJson)
    {
        if (string.IsNullOrWhiteSpace(actionPlanJson)) return;

        try
        {
            var plan = JsonSerializer.Deserialize<TriggerActionPlan>(actionPlanJson);
            if (plan?.SpecificMachineIds is not [> 0]) return;

            model.MachineId = plan.SpecificMachineIds[0];
            model.EnvironmentId = plan.EnvironmentId;
            model.BaselineDeploymentId = plan.BaselineDeploymentId;
        }
        catch (JsonException)
        {
            // Keep the rest of the history row readable if its old plan cannot be parsed.
        }
    }

    public async Task<TriggerPreExecutionResult> PrepareExecutionAsync(
        ProjectTriggerDefinition definition, ProjectTriggerRun run, TriggerActionPlan plan, CancellationToken ct)
    {
        var deferral = await autoDeploy.PrepareAsync(definition, run, plan, ct).ConfigureAwait(false);

        if (deferral != null)
            return deferral.Wait
                ? TriggerPreExecutionResult.Wait(deferral.Reason)
                : TriggerPreExecutionResult.Skip(deferral.Reason);

        return TriggerPreExecutionResult.Continue(planUpdated: true);
    }

    public async Task<TriggerEvaluation> EvaluateAsync(
        ProjectTriggerDefinition definition, TriggerObservation observation, string cursor, CancellationToken ct)
    {
        var configuration = ReadConfiguration(definition.ConfigurationJson);
        var evidence = JsonSerializer.Deserialize<AvailabilityEvidence>(observation.EvidenceJson, SquidJsonDefaults.CaseInsensitive);
        var categories = configuration.EventCategories.Length == 0 ? AvailabilityCategories : configuration.EventCategories;

        if (evidence == null || evidence.EventType != configuration.EventType || evidence.SpaceId != definition.SpaceId
            || evidence.EventId <= 0 || evidence.MachineId <= 0
            || (evidence.EventCategories == null
                ? configuration.EventCategories.Length > 0
                : !evidence.EventCategories.Any(categories.Contains))
            || !MatchesTags(configuration, evidence.Tags ?? evidence.Roles))
            return new TriggerEvaluation(cursor, [], "The machine event did not match the trigger.");

        var environments = DeploymentTargetFinder.ParseIds(evidence.EnvironmentIds)
            .Where(id => MatchesEnvironment(configuration, id)).Order();
        var occurrences = new List<TriggerOccurrence>();

        foreach (var environmentId in environments)
        {
            if (configuration.EnvironmentIds.Length == 0)
            {
                try
                {
                    await access.EnsureActionAsync(currentUser.Id.GetValueOrDefault(), definition,
                        new TriggerResourceScope(
                            DestinationEnvironmentId: environmentId,
                            RequiresDestinationHistoryRead: true,
                            RequiresUntenantedProject: true), ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is PermissionDeniedException or ValidationException)
                {
                    continue;
                }
            }

            occurrences.Add(new TriggerOccurrence(FormattableString.Invariant($"machine-available:{evidence.EventId}:{environmentId}:{evidence.MachineId}"),
                observation.EvidenceJson, new TriggerActionPlan
                {
                    EnvironmentId = environmentId,
                    SpecificMachineIds = [evidence.MachineId],
                    MachineAvailabilityEventId = evidence.EventId
                }));
        }

        return new TriggerEvaluation(cursor, occurrences, occurrences.Count == 0
            ? "The machine event did not match an authorized environment." : "A machine event matched the trigger.");
    }

    internal static DeploymentTargetTriggerConfiguration ReadConfiguration(string json)
    {
        ProjectTriggerConfiguration.Validate(json);

        try
        {
            using var document = JsonDocument.Parse(json);
            var input = NormalizeTags(document.RootElement);
            var configuration = input.Deserialize<DeploymentTargetTriggerConfiguration>(SquidJsonDefaults.CaseInsensitive);

            if (configuration == null || configuration.EventType != DeploymentTargetTriggerConfiguration.MachineBecameAvailable
                || configuration.EnvironmentIds == null || configuration.EnvironmentIds.Any(id => id <= 0)
                || configuration.EnvironmentIds.Distinct().Count() != configuration.EnvironmentIds.Length
                || configuration.EventCategories == null || configuration.EventCategories.Any(category => !SupportedCategories.Contains(category))
                || configuration.Tags == null || configuration.Tags.Any(string.IsNullOrWhiteSpace)
                || input.EnumerateObject().Any(property => !ConfigurationFields.Contains(property.Name)))
                throw new ProjectTriggerConfigurationException("Auto-deploy requires valid machine event categories, environment IDs, and target tags.");

            return configuration;
        }
        catch (JsonException)
        {
            throw new ProjectTriggerConfigurationException("Invalid deployment target auto-deploy configuration.");
        }
    }

    private static JsonElement NormalizeTags(JsonElement configuration)
    {
        string oldName = null;

        foreach (var property in configuration.EnumerateObject())
        {
            if (property.Name.Equals("tags", StringComparison.OrdinalIgnoreCase)) return configuration;
            if (property.Name.Equals("roles", StringComparison.OrdinalIgnoreCase)) oldName = property.Name;
        }

        if (oldName == null) return configuration;

        return JsonSerializer.SerializeToElement(configuration.EnumerateObject()
            .ToDictionary(p => p.Name == oldName ? "tags" : p.Name, p => p.Value));
    }

    internal static bool MatchesTags(DeploymentTargetTriggerConfiguration configuration, string machineTags)
        => configuration.Tags.Length == 0 || DeploymentTargetFinder.ParseRoles(machineTags).Overlaps(configuration.Tags);

    internal static bool MatchesEnvironment(DeploymentTargetTriggerConfiguration configuration, int environmentId)
        => environmentId > 0 && (configuration.EnvironmentIds.Length == 0 || configuration.EnvironmentIds.Contains(environmentId));

    internal static bool IsAvailable(Machine machine)
        => !machine.IsDisabled && IsDeployableHealthStatus(machine.HealthStatus);

    internal static bool IsDeployableHealthStatus(MachineHealthStatus healthStatus)
        => healthStatus is MachineHealthStatus.Healthy or MachineHealthStatus.HasWarnings;

    private static readonly string[] AvailabilityCategories =
        DeploymentTargetTriggerConfiguration.DefaultEventCategories.ToArray();

    private static readonly HashSet<string> SupportedCategories =
        new(DeploymentTargetTriggerConfiguration.AllEventCategories, StringComparer.Ordinal);

    internal static string CanonicalizePropertyNames(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return json;

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return json;

            var needsRewrite = false;
            var entries = new List<(string Name, JsonElement Value)>();

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (CanonicalFieldNames.TryGetValue(property.Name, out var canonical)
                    && !string.Equals(property.Name, canonical, StringComparison.Ordinal))
                {
                    needsRewrite = true;
                    entries.Add((canonical, property.Value));
                }
                else
                {
                    entries.Add((property.Name, property.Value));
                }
            }

            if (!needsRewrite) return json;

            using var stream = new System.IO.MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                foreach (var (name, value) in entries)
                {
                    writer.WritePropertyName(name);
                    value.WriteTo(writer);
                }
                writer.WriteEndObject();
            }

            return System.Text.Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException)
        {
            return json;
        }
    }

    private static readonly Dictionary<string, string> CanonicalFieldNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["schemaVersion"] = "schemaVersion",
        ["eventType"] = "eventType",
        ["eventCategories"] = "eventCategories",
        ["environmentIds"] = "environmentIds",
        ["tags"] = "tags",
        ["shouldRedeploy"] = "shouldRedeploy"
    };

    private static readonly HashSet<string> ConfigurationFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "schemaVersion", "eventType", "eventCategories", "environmentIds", "tags", "shouldRedeploy"
    };

    private sealed record AvailabilityEvidence(
        long EventId, string EventType, int MachineId, int SpaceId, string EnvironmentIds, string Tags, string Roles, string[] EventCategories);
}
