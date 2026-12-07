namespace Squid.Core.Services.Deployments.ActivityLog;

/// <summary>
/// How a run names the activity node of an action on a target, and the one way back from that name to the target, so a reader of the
/// activity tree (a task's per-step status) never parses a name the logger did not write.
/// </summary>
public static class ActivityNodeNames
{
    private const string OnTargetPrefix = "Executing on ";

    private const string WithoutTarget = "Executing";

    public static string ForAction(string machineName) => string.IsNullOrWhiteSpace(machineName) ? WithoutTarget : OnTargetPrefix + machineName;

    /// <summary>The target an action node names; null for one without a target, or a name another writer gave (an imported history).</summary>
    public static string TargetOf(string actionNodeName) => actionNodeName != null && actionNodeName.StartsWith(OnTargetPrefix, StringComparison.Ordinal) && actionNodeName.Length > OnTargetPrefix.Length ? actionNodeName[OnTargetPrefix.Length..] : null;
}
