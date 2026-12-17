using Squid.Core.Services.Plans;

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

    /// <summary>The release a deployment was asked for is another version than the caller named, with the release(s) of the named version in the same project, if any.</summary>
    public static string ReleaseVersionMismatch(int releaseId, string projectName, string actualVersion, string requestedVersion, IReadOnlyList<ReleaseOfVersion> holders)
    {
        var requested = PersonText.Value(requestedVersion.Trim());

        return $"Release {releaseId} of project \"{PersonText.Value(projectName)}\" is version {PersonText.Value(actualVersion)}, not {requested}; {HoldersOf(requested, holders)}";
    }

    private static string HoldersOf(string requested, IReadOnlyList<ReleaseOfVersion> holders) => holders.Count switch
    {
        0 => $"the project has no release of version {requested}.",
        1 => $"version {requested} is release {holders[0].ReleaseId}.",
        _ => $"version {requested} is {string.Join(", ", holders.Select(holder => $"release {holder.ReleaseId} (channel \"{PersonText.Value(holder.ChannelName)}\")"))}."
    };
}

/// <summary>A release of the version a deployment request named, with the channel it is in.</summary>
public sealed record ReleaseOfVersion(int ReleaseId, string ChannelName);
