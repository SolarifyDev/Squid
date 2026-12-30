using System.Globalization;

namespace Squid.Core.Services.LiveEvents;

/// <summary>One piece of long work that can be followed live: what kind of work it is, and which one.</summary>
public readonly record struct LiveTopic(string Kind, string Id)
{
    public const string ServerTaskKind = "server-task";

    public const string AssistantRunKind = "assistant-run";
    public const string MachineUpgradeKind = "machine-upgrade";
    public const string OctopusImportKind = "octopus-import";
    public const string AppSetupKind = "app-setup";
    public const string PackageAdviceKind = "package-advice";

    public static LiveTopic ServerTask(int taskId) => new(ServerTaskKind, taskId.ToString(CultureInfo.InvariantCulture));

    public static LiveTopic AssistantRun(Guid runId) => new(AssistantRunKind, runId.ToString("N"));

    public static LiveTopic MachineUpgrade(int machineId) => new(MachineUpgradeKind, machineId.ToString(CultureInfo.InvariantCulture));

    public static LiveTopic AppSetup(int setupId) => new(AppSetupKind, setupId.ToString(CultureInfo.InvariantCulture));

    public static LiveTopic PackageAdvice(int adviceId) => new(PackageAdviceKind, adviceId.ToString(CultureInfo.InvariantCulture));

    public static LiveTopic OctopusImport(Guid sessionId) => new(OctopusImportKind, sessionId.ToString("N"));
}
