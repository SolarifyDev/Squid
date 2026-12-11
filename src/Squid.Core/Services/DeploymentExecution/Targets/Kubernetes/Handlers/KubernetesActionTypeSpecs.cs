using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Kubernetes;

/// <summary>The property specs every Kubernetes action type shares, each read by one shared helper (namespace, apply flags, status check).</summary>
internal static class KubernetesActionTypeSpecs
{
    internal static readonly IReadOnlyList<ActionTargetKind> TargetKinds = [ActionTargetKind.KubernetesApi, ActionTargetKind.KubernetesAgent];

    internal static readonly PropertySpec Namespace = StringKey(KubernetesProperties.Namespace, "Set the namespace to deploy into.") with { Default = KubernetesDefaultValues.Namespace, Aliases = [KubernetesProperties.LegacyNamespace] };

    internal static readonly PropertySpec ServerSideApply = BoolKey(KubernetesProperties.ServerSideApplyEnabled, "Set True (exact case) to apply with kubectl server-side apply.");

    internal static readonly PropertySpec FieldManager = StringKey(KubernetesProperties.ServerSideApplyFieldManager, "Set the field manager name for server-side apply.") with { Default = "squid-deploy" };

    internal static readonly PropertySpec ForceConflicts = BoolKey(KubernetesProperties.ServerSideApplyForceConflicts, "Set True (exact case) to take ownership of conflicting fields in server-side apply.");

    internal static readonly PropertySpec ObjectStatusCheck = BoolKey(KubernetesProperties.ObjectStatusCheck, "Set True (exact case) to wait until the applied objects are ready.");

    internal static readonly PropertySpec ObjectStatusCheckTimeout = IntKey(KubernetesProperties.ObjectStatusCheckTimeout, "Set how many seconds the status check waits.", "300");

    internal static readonly PropertySpec WaitForJobs = BoolKey(KubernetesProperties.WaitForJobs, "Set False to stop the status check waiting for Jobs to complete.", True);

    internal static readonly PropertySpec Syntax = EnumKey(SpecialVariables.Action.ScriptSyntax, "Choose the shell that runs the generated apply script.", SpecialVariables.ScriptSyntax.Bash, Value(SpecialVariables.ScriptSyntax.Bash), Value(SpecialVariables.ScriptSyntax.PowerShell));

    internal static readonly PropertySpec PackageFeedId = IntKey(SpecialVariables.Action.PackageFeedId, "Set the id of the feed that holds the package.");

    internal static readonly PropertySpec PackageId = StringKey(SpecialVariables.Action.PackageId, "Set the package id; the release picks its version.");

    /// <summary>Namespace, server-side apply and the object status check: what every resource apply handler reads.</summary>
    internal static readonly IReadOnlyList<PropertySpec> Apply = [Namespace, ServerSideApply, FieldManager, ForceConflicts, ObjectStatusCheck, ObjectStatusCheckTimeout];

    internal static ActionTypeSpec Resource(string type, string displayName, string summary, ActionPackageModel package, IEnumerable<PropertySpec> properties, IReadOnlyDictionary<string, string> example) => new()
    {
        Type = type,
        DisplayName = displayName,
        Summary = summary,
        Category = ActionTypeCategory.Kubernetes,
        Scope = ActionTypeScope.Target,
        TargetKinds = TargetKinds,
        RunsOn = ActionRunsOn.Target,
        Package = package,
        Properties = properties.ToList(),
        Example = example,
        Status = ActionTypeStatus.Supported
    };
}
