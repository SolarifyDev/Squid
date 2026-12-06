using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// The settings every step has whatever its action type, as the pipeline reads them: keys of the step's properties (target tags, run on the
/// server, condition expression, parallelism, timeout, retries) and fields of the step and of its actions. One list, answered with every described
/// type (<see cref="ActionTypeSpec.CommonProperties"/>). An action's <c>workerPoolId</c> and the step keys <c>Squid.Action.WorkerPoolId</c> and
/// <c>Squid.Action.Container</c> are left out: they are stored, but nothing reads them when a step runs.
/// </summary>
public static class StepCommonPropertySpecs
{
    public const string ConditionField = "condition";
    public const string StartTriggerField = "startTrigger";
    public const string PackageRequirementField = "packageRequirement";
    public const string IsRequiredField = "isRequired";
    public const string IsDisabledField = "isDisabled";
    public const string EnvironmentsField = "environments";
    public const string ExcludedEnvironmentsField = "excludedEnvironments";
    public const string ChannelsField = "channels";

    /// <summary>The values of a step's <c>condition</c>; an empty one runs as <see cref="Success"/>.</summary>
    public static class Conditions
    {
        public const string Success = "Success";
        public const string Failure = "Failure";
        public const string Always = "Always";
        public const string Variable = "Variable";
    }

    public static readonly IReadOnlyList<PropertySpec> All =
    [
        OnStep(StringKey(SpecialVariables.Step.TargetRoles, "Enter the target tags (roles) the step runs on, comma-separated; a target with any of them matches. Empty: every target.")),
        OnStep(BoolKey(SpecialVariables.Step.RunOnServer, "True: run the step once on the Squid server instead of on targets; its target tags are then ignored.")),
        OnStep(StringKey(SpecialVariables.Step.ConditionExpression, "With condition Variable: the expression that must be truthy for the step to run, e.g. #{RunMigrations}.")),
        OnStep(IntKey(SpecialVariables.Step.MaxParallelism, "The most targets the step runs on at once; empty or 0 runs on all of them at once.")),
        OnStep(StringKey(SpecialVariables.Step.Timeout, "Stop the step after this many seconds (or hh:mm:ss); empty: no limit.")),
        OnStep(BoolKey(SpecialVariables.Step.RetriesEnabled, "True: retry a failed action on its target before the step fails.")),
        OnStep(IntKey(SpecialVariables.Step.RetriesCount, "With retries enabled: how many retries, 1 to 3.", "1")),
        StepField(EnumKey(ConditionField, "When the step runs: while all went well, only after a failure, always, or when the condition expression is truthy.", Conditions.Success, Value(Conditions.Success), Value(Conditions.Failure), Value(Conditions.Always), Value(Conditions.Variable))),
        StepField(EnumKey(StartTriggerField, "StartWithPrevious runs the step in parallel with the step before it.", SpecialVariables.StartTriggers.StartAfterPrevious, Value(SpecialVariables.StartTriggers.StartAfterPrevious), Value(SpecialVariables.StartTriggers.StartWithPrevious))),
        StepField(EnumKey(PackageRequirementField, "BeforePackageAcquisition runs the step before packages are downloaded to the targets.", SpecialVariables.PackageRequirements.LetSquidDecide, Value(SpecialVariables.PackageRequirements.LetSquidDecide), Value(SpecialVariables.PackageRequirements.BeforePackageAcquisition), Value(SpecialVariables.PackageRequirements.AfterPackageAcquisition))),
        StepField(BoolKey(IsRequiredField, "True: a failure fails the deployment at once; False: the steps after it still run.")),
        StepField(BoolKey(IsDisabledField, "True: the step is skipped.")),
        ActionField(IdsKey(EnvironmentsField, "The environment ids the action runs in; empty: every environment.")),
        ActionField(IdsKey(ExcludedEnvironmentsField, "The environment ids the action never runs in.")),
        ActionField(IdsKey(ChannelsField, "The channel ids the action runs for; empty: every channel.")),
        ActionField(BoolKey(IsDisabledField, "True: the action is skipped."))
    ];

    /// <summary>The keys that belong in a step's properties, never in an action's.</summary>
    public static IReadOnlySet<string> StepPropertyKeys { get; } = All.Where(p => p.Location == PropertyLocation.StepProperty).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);

    private static PropertySpec IdsKey(string key, string help) => new() { Key = key, Type = ActionPropertyType.IdList, Help = help };

    private static PropertySpec OnStep(PropertySpec spec) => spec with { Location = PropertyLocation.StepProperty };

    private static PropertySpec StepField(PropertySpec spec) => spec with { Location = PropertyLocation.StepField };

    private static PropertySpec ActionField(PropertySpec spec) => spec with { Location = PropertyLocation.ActionField };
}
