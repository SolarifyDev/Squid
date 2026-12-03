namespace Squid.Core.Services.Deployments.Deployments;

/// <summary>
/// The blocking reasons of a deployment preview that callers tell apart: the preview writes them and a plan's deployment previewer recognises
/// them by the same text, so the wording can change here without a caller missing it.
/// </summary>
public static class DeploymentPreviewReasons
{
    public static string ReleaseNotFound(int releaseId) => $"Release {releaseId} not found.";

    public static string EnvironmentNotFound(int environmentId) => $"Environment {environmentId} not found.";

    public static string EnvironmentNotAllowed(int environmentId, int lifecycleId, IReadOnlyCollection<int> allowedEnvironmentIds) => $"Environment {environmentId} is not allowed by lifecycle {lifecycleId} progression. Allowed: {(allowedEnvironmentIds.Count == 0 ? "<none>" : string.Join(", ", allowedEnvironmentIds))}.";
}
