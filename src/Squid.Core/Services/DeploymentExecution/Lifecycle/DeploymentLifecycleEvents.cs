using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Script;

namespace Squid.Core.Services.DeploymentExecution.Lifecycle;

public class DeploymentEventContext
{
    // Step correlation
    public int StepDisplayOrder { get; init; }
    public string StepName { get; init; }
    public string StepType { get; init; }

    // Pause
    /// <summary>
    /// Why a deployment paused, in operator-facing terms, when no interruption explains it.
    /// Null for interruption-driven pauses, which keep the default wording.
    /// </summary>
    public string PauseReason { get; init; }

    // Target
    public string MachineName { get; init; }
    public CommunicationStyle CommunicationStyle { get; init; }
    public List<Machine> Targets { get; init; }
    public HashSet<string> Roles { get; init; }

    // Action
    public string ActionName { get; init; }
    public string ActionType { get; init; }
    public int ActionSortOrder { get; init; }

    // Result
    public int ExitCode { get; init; }
    public bool Failed { get; init; }
    public bool Skipped { get; init; }
    public string Error { get; init; }
    public string Message { get; init; }
    public Exception Exception { get; init; }

    // Eligibility
    public StepEligibilityResult? StepEligibility { get; init; }
    public ActionEligibilityResult? ActionEligibility { get; init; }

    // Packages — flat fields (backward-compatible; prefer Packages property)
    public List<ReleaseSelectedPackage> SelectedPackages { get; init; }
    public string PackageId { get; init; }
    public string PackageVersion { get; init; }
    public int PackageFeedId { get; init; }
    public long PackageSizeBytes { get; init; }
    public string PackageHash { get; init; }
    public string PackageLocalPath { get; init; }
    public int PackageIndex { get; init; }
    public int PackageCount { get; init; }
    public long PackageTotalSizeBytes { get; init; }
    public string PackageError { get; init; }

    // Packages — nested context (primary accessor; populated alongside flat fields)
    public DeploymentPackageContext Packages { get; init; }

    // Script output
    public ScriptExecutionResult ScriptResult { get; init; }

    // Live script output chunk (incremental lines streamed while the script is still running)
    public IReadOnlyList<ScriptOutputLine> ScriptOutputChunk { get; init; }

    // Output variables
    public List<string> OutputVariableNames { get; init; }
    public IReadOnlyList<string> SensitiveOutputValues { get; init; }

    // Guided failure / Manual intervention
    public string GuidedFailureResolution { get; init; }
    public string InterruptionAdministratorOverrideBy { get; init; }
    public InterruptionType? InterruptionType { get; init; }

    // Health check
    public bool? HealthCheckHealthy { get; init; }
    public string HealthCheckDetail { get; init; }
    public int HealthCheckHealthyCount { get; init; }
    public int HealthCheckUnhealthyCount { get; init; }
}

public abstract record DeploymentLifecycleEvent(DeploymentEventContext Context);

// === Deployment ===
public sealed record DeploymentStartingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record DeploymentResumingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record DeploymentSucceededEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record DeploymentFailedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Server-Only ===
public sealed record ServerOnlyDeploymentDetectedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record RunOnServerExecutingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Target Preparation ===
public sealed record TargetsResolvedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record UnhealthyTargetsExcludedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record TargetPreparingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record TargetTransportMissingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record MachineConstraintsResolvedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Packages ===
public sealed record PackagesAcquiringEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record PackageDownloadingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record PackageDownloadedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record PackageDownloadFailedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record PackagesAcquiredEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record PackagesReleasedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Steps ===
public sealed record StepStartingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record StepNoMatchingTargetsEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record StepSkippedOnTargetEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record StepConditionMetEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record StepExecutingOnTargetEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record StepCompletedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Actions (pre-execution, logged under step node) ===
public sealed record ActionManuallyExcludedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionSkippedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionNoHandlerEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionCapabilityFilteredEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionRunningEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionPreparationFailedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionPreparationWarningEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionPreparationNoteEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Actions (execution, has own activity node) ===
public sealed record ActionExecutingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionSucceededEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ActionFailedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Script Output ===
public sealed record ScriptProgressReceivedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ScriptOutputReceivedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record OutputVariablesCapturedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Guided Failure ===
public sealed record GuidedFailurePromptEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record GuidedFailureResolvedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Manual Intervention ===
public sealed record ManualInterventionPromptEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record ManualInterventionResolvedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Health Check ===
public sealed record HealthCheckStartingEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record HealthCheckTargetResultEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record HealthCheckCompletedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

// === Cancellation / Pause / Timeout ===
public sealed record DeploymentCancelledEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record DeploymentPausedEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);
public sealed record DeploymentTimedOutEvent(DeploymentEventContext Context) : DeploymentLifecycleEvent(Context);

/// <summary>Emitted just before an outcome's state write, carrying the announcement that will follow it if the write applies.</summary>
public sealed record DeploymentCompletingEvent(DeploymentLifecycleEvent Announcement) : DeploymentLifecycleEvent(Announcement.Context);
