using Squid.Core.Extensions;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Planning;
using Squid.Core.VariableSubstitution;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Constants;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Validation;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Hardening;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

public sealed partial class ExecuteStepsPhase
{
    private record PreparedAction(
        List<VariableDto> EffectiveVariables,
        IActionHandler Handler,
        ActionExecutionContext Context,
        VariableDictionary VariableDictionary);

    private async Task<List<PreparedAction>> PrepareStepActionsAsync(
        DeploymentStepDto step,
        List<DeploymentActionDto> eligibleActions,
        VariableScopeContext baseScopeContext,
        DeploymentTargetContext tc,
        int stepDisplayOrder,
        CancellationToken ct)
    {
        var stepResults = new List<PreparedAction>();
        var planned = LookupPlannedStep(step);

        foreach (var action in eligibleActions)
        {
            if (actionHandlerRegistry.ResolveScope(action) == ExecutionScope.StepLevel)
                continue;

            if (IsDispatchBlockedByCapability(planned, action.Id, tc.Machine.Id))
            {
                await EmitCapabilityFilteredAsync(planned, action, tc, stepDisplayOrder, ct).ConfigureAwait(false);
                continue;
            }

            var handler = actionHandlerRegistry.Resolve(action);

            if (handler == null)
            {
                var message =
                    $"No action handler is registered for action '{action.Name}' (type '{action.ActionType}') " +
                    $"in step '{step.Name}'. Update the action type or deploy a Squid build that includes its handler.";

                Log.Error("[Deploy] {Message}", message);

                await lifecycle.EmitAsync(new ActionNoHandlerEvent(new DeploymentEventContext
                {
                    StepDisplayOrder = stepDisplayOrder,
                    ActionType = action.ActionType,
                    Message = message
                }), ct).ConfigureAwait(false);

                throw new DeploymentValidationException(message);
            }

            await lifecycle.EmitAsync(new ActionRunningEvent(new DeploymentEventContext { StepDisplayOrder = stepDisplayOrder, ActionName = action.Name, MachineName = tc.Machine.Name }), ct).ConfigureAwait(false);

            var actionScopeContext = baseScopeContext with { ActionId = action.Id, ActionName = action.Name };
            var actionEffective = EffectiveVariableBuilder.BuildEffectiveVariables(_ctx.Variables, tc, actionScopeContext);

            // Expand action property templates against deployment/endpoint variables FIRST.
            // Do NOT promote raw action properties into the dictionary before expansion —
            // IIS (and other) builders also ship ctx.Variables into the agent script
            // ($SquidVariables). If those values still contain #{tokens}, whole-script
            // assertions and agent-side rewriters see unresolved templates.
            var expansionDictionary = VariableDictionaryFactory.Create(actionEffective);
            var expandedAction = VariableExpander.ExpandActionProperties(action, expansionDictionary);

            // Now promote expanded properties + package version for Calamari / agent consumers.
            var actionVariables = EffectiveVariableBuilder.BuildActionVariables(actionEffective, expandedAction, _ctx.SelectedPackages);
            var variableDictionary = VariableDictionaryFactory.Create(actionVariables);

            var context = new ActionExecutionContext
            {
                Step = step,
                Action = expandedAction,
                Variables = actionVariables,
                ReleaseVersion = _ctx.Release?.Version,
                SelectedPackages = _ctx.SelectedPackages?
                    .Select(sp => new Message.Models.Deployments.Release.SelectedPackageDto
                    {
                        ActionName = sp.ActionName,
                        PackageReferenceName = sp.PackageReferenceName,
                        Version = sp.Version
                    }).ToList() ?? new(),
                AcquiredPackagePaths = BuildAcquiredPackagePaths(expandedAction)
            };

            stepResults.Add(new PreparedAction(actionVariables, handler, context, variableDictionary));
        }

        return stepResults;
    }

    private List<PackageAcquisitionResult> BuildPackageReferences(DeploymentActionDto action)
    {
        if (string.Equals(action.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase)
            && RunScriptSourceConfiguration.GetConfiguredSource(action) == SpecialVariables.ScriptSources.Package)
            return FindAcquiredScriptPackages(action).Select(package => _ctx.AcquiredReleasePackages[package]).Distinct().ToList();

        var actionName = action.Name;
        if (string.IsNullOrEmpty(actionName) || _ctx.SelectedPackages is not { Count: > 0 })
            return new List<PackageAcquisitionResult>();

        var selectedActionNames = _ctx.SelectedPackages
            .Select(p => p.ActionName)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        Log.Information(
            "[Deploy] BuildPackageReferences called for action '{ActionName}'. Selected package action names: {SelectedActionNames}",
            actionName,
            selectedActionNames);

        var selected = _ctx.SelectedPackages
            .Where(p => string.Equals(p.ActionName, actionName, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(p.PackageReferenceName))
            .DistinctBy(p => p.PackageReferenceName, StringComparer.OrdinalIgnoreCase);

        var resolved = selected
            .Select(package => _ctx.AcquiredReleasePackages.Count == 0
                ? FindAcquiredPackage(package.PackageReferenceName)
                : _ctx.AcquiredReleasePackages.GetValueOrDefault(package))
            .Where(package => package != null)
            .ToList();

        if (resolved.Count == 0)
        {
            Log.Warning(
                "[Deploy] No package references resolved for action '{ActionName}'. Selected package action names were: {SelectedActionNames}",
                actionName,
                selectedActionNames);
        }

        return resolved;
    }

    private PackageAcquisitionResult? FindAcquiredPackage(string packageReferenceName)
    {
        if (_ctx.AcquiredPackages.TryGetValue(packageReferenceName, out var package))
            return package;

        return _ctx.AcquiredPackages
            .FirstOrDefault(kv => string.Equals(kv.Key, packageReferenceName, StringComparison.OrdinalIgnoreCase))
            .Value;
    }

    private Dictionary<string, string> BuildAcquiredPackagePaths(DeploymentActionDto action)
    {
        var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (!string.Equals(action.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase)
            || RunScriptSourceConfiguration.GetConfiguredSource(action) != SpecialVariables.ScriptSources.Package)
            return paths;

        var packageId = action.GetProperty(SpecialVariables.Action.PackageId);

        foreach (var selected in FindAcquiredScriptPackages(action))
        {
            var acquired = _ctx.AcquiredReleasePackages[selected];

            if (!paths.TryAdd(selected.PackageReferenceName, acquired.LocalPath) && paths[selected.PackageReferenceName] != acquired.LocalPath)
                throw new DeploymentValidationException($"RunScript action '{action.Name}' has more than one selected archive for package '{packageId}'.");
        }

        return paths;
    }

    private List<ReleaseSelectedPackage> FindAcquiredScriptPackages(DeploymentActionDto action)
    {
        var packageId = action.GetProperty(SpecialVariables.Action.PackageId);
        var candidates = (_ctx.SelectedPackages ?? []).Where(package =>
            string.Equals(package.ActionName, action.Name, StringComparison.OrdinalIgnoreCase)
            && string.Equals(package.PackageReferenceName, packageId, StringComparison.OrdinalIgnoreCase)
            && _ctx.AcquiredReleasePackages.TryGetValue(package, out var acquired) && !string.IsNullOrWhiteSpace(acquired.LocalPath)).ToList();

        // A single Release selection may override the configured feed. The configured feed disambiguates shared names.
        if (candidates.Count <= 1 || !int.TryParse(action.GetProperty(SpecialVariables.Action.PackageFeedId), out var feedId)) return candidates;

        var configuredFeed = candidates.Where(package => package.FeedId == feedId).ToList();

        return configuredFeed.Count > 0 ? configuredFeed : candidates;
    }

    private static SensitiveValueMasker BuildSensitiveMasker(List<VariableDto> variables)
    {
        var sensitiveValues = variables.Where(v => v.IsSensitive && !string.IsNullOrEmpty(v.Value)).Select(v => v.Value);
        var masker = new SensitiveValueMasker(sensitiveValues);

        return masker.ValueCount > 0 ? masker : null;
    }

    private static HashSet<string> ExtractStepRoles(DeploymentStepDto step)
    {
        var rolesProp = step.Properties?.FirstOrDefault(p => p.PropertyName == SpecialVariables.Step.TargetRoles);

        if (rolesProp == null || string.IsNullOrEmpty(rolesProp.PropertyValue))
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        return DeploymentTargetFinder.ParseCsvRoles(rolesProp.PropertyValue);
    }

    private static bool IsDispatchBlockedByCapability(PlannedStep? planned, int actionId, int machineId)
    {
        if (planned == null) return false;

        var dispatch = planned.Actions
            .FirstOrDefault(a => a.ActionId == actionId)
            ?.Dispatches
            .FirstOrDefault(d => d.Target.MachineId == machineId);

        return dispatch is { Validation.IsValid: false };
    }

    private async Task EmitCapabilityFilteredAsync(PlannedStep planned, DeploymentActionDto action, DeploymentTargetContext tc, int stepDisplayOrder, CancellationToken ct)
    {
        var dispatch = planned.Actions
            .FirstOrDefault(a => a.ActionId == action.Id)
            ?.Dispatches
            .FirstOrDefault(d => d.Target.MachineId == tc.Machine.Id);

        var message = dispatch != null
            ? string.Join("; ", dispatch.Validation.Violations.Select(v => v.Message))
            : "dispatch blocked by capability validation";

        // Capability enforcement (Rule 11). Strict already failed pre-flight in
        // PlanDeploymentPhase, so here we only distinguish off (quiet, debug) from
        // warn (the default — a visible warning naming the strict/off escape
        // hatch). Both still skip the incompatible dispatch + emit the deploy-log
        // event, so warn reproduces the prior behaviour exactly (non-breaking).
        if (CapabilityEnforcement.ResolveMode() == EnforcementMode.Off)
            Log.Debug("[Deploy] Action {ActionName} skipped on {MachineName} (capability mismatch, enforcement=off): {Message}", action.Name, tc.Machine.Name, message);
        else
            Log.Warning("[Deploy] Action {ActionName} skipped on {MachineName}: {Message}. Set {EnvVar}=strict to fail the deployment instead, or =off to silence.", action.Name, tc.Machine.Name, message, CapabilityEnforcement.EnvVar);

        await lifecycle.EmitAsync(new ActionCapabilityFilteredEvent(new DeploymentEventContext
        {
            StepDisplayOrder = stepDisplayOrder,
            ActionName = action.Name,
            ActionType = action.ActionType,
            MachineName = tc.Machine.Name,
            CommunicationStyle = tc.CommunicationStyle,
            Message = message
        }), ct).ConfigureAwait(false);
    }

    private async Task EmitPreparationWarningsAsync(List<string> warnings, int stepDisplayOrder, string actionName, string machineName, CancellationToken ct)
    {
        if (warnings.Count == 0) return;

        foreach (var warning in warnings)
        {
            await lifecycle.EmitAsync(new ActionPreparationWarningEvent(new DeploymentEventContext
            {
                StepDisplayOrder = stepDisplayOrder,
                ActionName = actionName,
                MachineName = machineName,
                Message = warning
            }), ct).ConfigureAwait(false);
        }
    }
}
