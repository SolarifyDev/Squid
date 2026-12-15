using System.Text.Json.Serialization;

namespace Squid.Message.Models.Deployments.Deployment;

public class DeploymentPreviewResult
{
    public bool CanDeploy { get; set; }

    /// <summary>The names a person confirming the deployment reads, as the server holds them. Each is absent while its record is (a missing release or environment is a blocking reason).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string ReleaseVersion { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ProjectId { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string ProjectName { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string EnvironmentName { get; set; }

    /// <summary>The version of the release last deployed successfully to the environment; absent when none was or it could not be read.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string CurrentReleaseVersion { get; set; }

    public List<string> BlockingReasons { get; set; } = [];

    public int AvailableMachineCount { get; set; }

    public int? LifecycleId { get; set; }

    public List<int> AllowedEnvironmentIds { get; set; } = [];

    public List<DeploymentPreviewTargetResult> CandidateTargets { get; set; } = [];

    /// <summary>
    /// Targets that matched the environment but were excluded by the project's Transient
    /// Deployment Targets policy (unavailable / unhealthy) — the same exclusion the real
    /// deployment applies. Surfaced so the UI can explain why the available count is lower
    /// than the number of machines in the environment.
    /// </summary>
    public List<DeploymentPreviewTargetResult> ExcludedTargets { get; set; } = [];

    public List<DeploymentPreviewStepResult> Steps { get; set; } = [];

    /// <summary>
    /// The release's prompted variables, one per name, each with whether this request gives it a value and whether the deployment would fail
    /// without one. Absent when the release prompts for none. Informational: a missing one does not change <see cref="CanDeploy"/> (the run
    /// refuses it when it starts, as it always did); a plan of the deployment blocks on it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DeploymentPromptedVariableResult> PromptedVariables { get; set; }

    public string Message => CanDeploy
        ? "Deployment preview passed."
        : string.Join("; ", BlockingReasons);
}

/// <summary>A variable the deployment asks a person for when it is created (its prompt), by name.</summary>
public class DeploymentPromptedVariableResult
{
    public string Name { get; set; }

    public string Label { get; set; }

    public string Description { get; set; }

    public bool IsRequired { get; set; }

    /// <summary>A sensitive variable: its value goes in <c>sensitiveFormValues</c> (in a plan, as <c>{"$secret": …}</c>), never in <c>formValues</c>.</summary>
    public bool IsSensitive { get; set; }

    /// <summary>The request gives it a non-empty value.</summary>
    public bool IsProvided { get; set; }

    /// <summary>Required, not provided and without a default: the run would fail before its first step.</summary>
    public bool IsMissing { get; set; }
}

public class DeploymentPreviewTargetResult
{
    public int MachineId { get; set; }

    public string MachineName { get; set; }

    public List<string> Roles { get; set; } = [];

    /// <summary>Machine health at preview time (e.g. Healthy / Unavailable / Unhealthy / Unknown).</summary>
    public string HealthStatus { get; set; } = string.Empty;
}

public class DeploymentPreviewStepResult
{
    public int StepId { get; set; }

    public int StepOrder { get; set; }

    public string StepName { get; set; }

    public bool IsDisabled { get; set; }

    public bool IsApplicable { get; set; }

    public bool IsStepLevelOnly { get; set; }

    public bool IsRunOnServer { get; set; }

    public string Reason { get; set; }

    public List<int> RunnableActionIds { get; set; } = [];

    public List<string> RequiredRoles { get; set; } = [];

    public List<DeploymentPreviewTargetResult> MatchedTargets { get; set; } = [];
}
