using Squid.Core.Persistence.Entities.Deployments;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers;

public sealed record ProjectTriggerDefinition(
    int ProjectId, int SpaceId, string TriggerType, string ActionType, string ConfigurationJson);

/// <summary>Configuration references that determine which project and environment permissions are required.</summary>
public sealed record TriggerResourceScope(
    int? ChannelId = null, int? SourceEnvironmentId = null, int? DestinationEnvironmentId = null,
    IReadOnlyList<int> DestinationEnvironmentIds = null, bool AllDestinationEnvironments = false,
    bool RequiresReleaseView = false, bool RequiresDestinationHistoryRead = false,
    bool RequiresUntenantedProject = false)
{
    internal IReadOnlyList<int> Destinations => DestinationEnvironmentIds
        ?? (DestinationEnvironmentId is int id ? [id] : []);

    internal bool MatchesDestination(int? environmentId)
    {
        if (AllDestinationEnvironments) return environmentId is > 0;
        if (DestinationEnvironmentIds == null) return DestinationEnvironmentId == environmentId;

        return environmentId is int id && DestinationEnvironmentIds.Contains(id);
    }
}

public record TriggerObservation(string SourceKey, string EvidenceJson, DateTimeOffset ObservedAt)
{
    public DateTimeOffset? WindowStart { get; init; }
}

/// <summary>One stable source event resolves to an action or a skip reason visible to project viewers. Keep credentials and raw provider errors out of the reason and evidence.</summary>
public sealed record TriggerOccurrence(
    string OccurrenceKey, string EvidenceJson, TriggerActionPlan Action = null, string SkipReason = null);

/// <summary>Summary is shown to project viewers. Return a short operational outcome without credentials or raw exception text.</summary>
public sealed record TriggerEvaluation(
    string NextCursor, IReadOnlyList<TriggerOccurrence> Occurrences, string Summary, DateTimeOffset? NextDueAt = null);

public sealed record TriggerPreExecutionResult(string Reason = null, bool Defer = false, bool PlanUpdated = false)
{
    public static TriggerPreExecutionResult Skip(string reason) => new(reason, Defer: false);
    public static TriggerPreExecutionResult Wait(string reason) => new(reason, Defer: true);
    public static TriggerPreExecutionResult Continue(bool planUpdated = false) => new(PlanUpdated: planUpdated);
}

/// <summary>Persisted action input. Store immutable identifiers and credential references only.</summary>
public sealed class TriggerActionPlan
{
    public int? ChannelId { get; set; }
    public int? SourceEnvironmentId { get; set; }
    public int? EnvironmentId { get; set; }
    public int? ReleaseId { get; set; }
    public int? BaselineDeploymentId { get; set; }
    public long? MachineAvailabilityEventId { get; set; }
    public string Version { get; set; }
    public string PackageReferenceFingerprint { get; set; }
    public List<CreateReleaseSelectedPackageDto> SelectedPackages { get; set; } = new();
    public List<CreateReleaseSelectedPackageDto> ExternalFeedChanges { get; set; } = new();
    public List<int> SpecificMachineIds { get; set; } = new();
    public List<int> SkipActionIds { get; set; } = new();
    public bool UseGuidedFailure { get; set; }
}

public sealed record TriggerActionResult(int ReleaseId, int? DeploymentId = null, int? TaskId = null)
{
    public bool ReleaseReused { get; init; }
}

public interface IProjectTriggerHandler : IScopedDependency
{
    string TriggerType { get; }
    IReadOnlyList<string> ActionTypes { get; }

    Task<TriggerResourceScope> ValidateAsync(ProjectTriggerDefinition definition, CancellationToken ct);

    TriggerResourceScope TryExtractScope(ProjectTriggerDefinition definition) => null;

    Task<TriggerEvaluation> EvaluateAsync(
        ProjectTriggerDefinition definition, TriggerObservation observation, string cursor, CancellationToken ct);

    ProjectTriggerState CreateInitialState(ProjectTrigger trigger) => null;

    DateTimeOffset? ResolveInitialWindowStart(ProjectTrigger trigger, ProjectTriggerState state) => null;

    void EnrichHistoryItem(ProjectTriggerRunDto model, string evidenceJson, string actionPlanJson) { }

    Task<TriggerPreExecutionResult> PrepareExecutionAsync(
        ProjectTriggerDefinition definition, ProjectTriggerRun run, TriggerActionPlan plan, CancellationToken ct)
        => Task.FromResult<TriggerPreExecutionResult>(null);
}

public interface IProjectTriggerWriteValidator
{
    Task ValidateForWriteAsync(ProjectTriggerDefinition definition, CancellationToken ct);

    /// <summary>Whether a differently formatted configuration preserves the same execution and source cursors.</summary>
    bool HasEquivalentConfiguration(ProjectTriggerDefinition definition, string storedConfiguration) => false;
}

public interface IProjectTriggerRegistry : IScopedDependency
{
    IReadOnlyList<ProjectTriggerCapability> Capabilities { get; }

    IProjectTriggerHandler Resolve(string triggerType, string actionType);

    bool TryResolve(string triggerType, string actionType, out IProjectTriggerHandler handler);
}

public interface ITriggerBusinessActions : IScopedDependency
{
    Task<TriggerActionResult> ExecuteAsync(
        ProjectTriggerDefinition definition, string actionType, TriggerActionPlan plan, CancellationToken ct);
}
