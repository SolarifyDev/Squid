using System.Linq;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Ssh;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// Drift guards for the action type catalog: a handler without a spec, a constant nobody marked Reserved, a transport list that disagrees
/// with the specs' target kinds, or a malformed spec or example fails the build instead of reaching an agent.
/// </summary>
public class ActionTypeCatalogGuardTests
{
    // ── Handler ↔ spec (one to one; handler-less constants are Reserved) ──

    [Fact]
    public void EveryHandler_HasExactlyOneSupportedSpec_AndEverySupportedSpec_HasAHandler()
    {
        var handlerTypes = ActionTypeCatalog.Handlers().Select(h => h.ActionType).ToList();
        var supported = ActionTypeCatalog.Specs.Where(s => s.Status == ActionTypeStatus.Supported).Select(s => s.Type).ToList();

        handlerTypes.Count.ShouldBe(21, "the catalog covers 21 runnable action types; update this pin together with the new handler and its descriptor");
        handlerTypes.OrderBy(t => t).ShouldBe(supported.OrderBy(t => t), ignoreOrder: false, "every IActionHandler needs exactly one Supported IActionTypeDescriptor (and the reverse)");
    }

    [Fact]
    public void EveryActionTypeConstant_HasOneSpec_AndConstantsWithoutAHandler_AreReserved()
    {
        var handlerTypes = ActionTypeCatalog.Handlers().Select(h => h.ActionType).ToHashSet(StringComparer.OrdinalIgnoreCase);

        ActionTypeCatalog.Descriptors.Select(d => d.Spec.Type).ShouldBeUnique();
        ActionTypeCatalog.Specs.Select(s => s.Type).OrderBy(t => t).ShouldBe(SpecialVariables.ActionTypes.All.OrderBy(t => t));

        foreach (var spec in ActionTypeCatalog.Specs.Where(s => !handlerTypes.Contains(s.Type)))
            spec.Status.ShouldBe(ActionTypeStatus.Reserved, $"{spec.Type} has no handler, so its spec must be Reserved");

        ActionTypeCatalog.Specs.Where(s => s.Status == ActionTypeStatus.Reserved).Select(s => s.Type).OrderBy(t => t).ShouldBe([SpecialVariables.ActionTypes.DeployIngress, SpecialVariables.ActionTypes.DeployRelease, SpecialVariables.ActionTypes.HttpRequest]);
    }

    [Fact]
    public void Registry_FindsSpecsCaseInsensitively_AndListsThemInTypeOrder()
    {
        ActionTypeCatalog.Registry.Find("squid.script").ShouldBeSameAs(RunScriptActionTypeDescriptor.Definition);
        ActionTypeCatalog.Registry.Find("Squid.Unknown").ShouldBeNull();
        ActionTypeCatalog.Registry.Find(null).ShouldBeNull();
        ActionTypeCatalog.Registry.All.Select(s => s.Type).ShouldBe(ActionTypeCatalog.Registry.All.Select(s => s.Type).OrderBy(t => t, StringComparer.Ordinal));
    }

    // ── Transports (SupportedActionTypes = the types whose spec names the transport's target kind) ──

    private static readonly IReadOnlyDictionary<Type, (ActionTargetKind Kind, ITransportCapabilities Capability)> Transports = new Dictionary<Type, (ActionTargetKind, ITransportCapabilities)>
    {
        [typeof(ServerTransport)] = (ActionTargetKind.Server, ServerTransport.Capability),
        [typeof(SshTransport)] = (ActionTargetKind.Ssh, SshTransport.Capability),
        [typeof(TentacleListeningTransport)] = (ActionTargetKind.TentacleListening, TentacleListeningTransport.Capability),
        [typeof(TentaclePollingTransport)] = (ActionTargetKind.TentaclePolling, TentaclePollingTransport.Capability),
        [typeof(KubernetesApiTransport)] = (ActionTargetKind.KubernetesApi, KubernetesApiTransport.Capability),
        [typeof(KubernetesAgentTransport)] = (ActionTargetKind.KubernetesAgent, KubernetesAgentTransport.Capability),
        [typeof(OpenClawTransport)] = (ActionTargetKind.OpenClaw, OpenClawTransport.Capability)
    };

    [Fact]
    public void EveryTransport_IsMappedToATargetKind()
    {
        var transports = typeof(DeploymentTransport).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(DeploymentTransport).IsAssignableFrom(t));

        transports.ShouldAllBe(t => Transports.ContainsKey(t), "a new transport needs a target kind here and in the specs of the action types it accepts");
        Transports.Values.Select(v => v.Kind).OrderBy(k => k).ShouldBe(System.Enum.GetValues<ActionTargetKind>());
    }

    [Fact]
    public void EveryTransport_SupportedActionTypes_EqualTheSpecsNamingItsTargetKind()
    {
        foreach (var (transport, (kind, capability)) in Transports)
        {
            var fromSpecs = ActionTypeCatalog.Specs.Where(s => s.TargetKinds.Contains(kind)).Select(s => s.Type).OrderBy(t => t);

            capability.SupportedActionTypes.OrderBy(t => t).ShouldBe(fromSpecs, $"{transport.Name}.Capability.SupportedActionTypes and the specs' TargetKinds ({kind}) disagree");
        }
    }

    [Fact]
    public void EverySyntaxProperty_AllowsExactlyTheSyntaxesItsTargetsRun()
    {
        foreach (var spec in ActionTypeCatalog.Specs)
        {
            var syntax = spec.Properties.SingleOrDefault(p => p.Key == SpecialVariables.Action.ScriptSyntax);

            if (syntax == null) continue;

            var runnable = Transports.Values.Where(t => spec.TargetKinds.Contains(t.Kind)).SelectMany(t => t.Capability.SupportedSyntaxes).Select(s => s.ToString()).Distinct().OrderBy(s => s);

            syntax.AllowedValues.Select(v => v.Value).OrderBy(v => v).ShouldBe(runnable, $"{spec.Type}: offer exactly the syntaxes its target kinds' transports run");
        }
    }

    // ── Spec shape ──

    [Theory]
    [MemberData(nameof(ActionTypeCatalog.SpecTypes), MemberType = typeof(ActionTypeCatalog))]
    public void Spec_IsTerseAndComplete(string actionType)
    {
        var spec = ActionTypeCatalog.Spec(actionType);

        spec.DisplayName.ShouldNotBeNullOrWhiteSpace();
        spec.Summary.ShouldNotBeNullOrWhiteSpace();
        spec.Summary.Length.ShouldBeLessThanOrEqualTo(120, spec.Summary);
        spec.Properties.Select(p => p.Key).ShouldBeUnique();
        spec.Properties.SelectMany(p => p.Aliases ?? []).ShouldAllBe(a => spec.Properties.All(p => !string.Equals(p.Key, a, StringComparison.OrdinalIgnoreCase)), "an alias must not also be a declared key");

        foreach (var property in spec.Properties) AssertPropertyShape(spec, property);
    }

    [Theory]
    [MemberData(nameof(ActionTypeCatalog.SpecTypes), MemberType = typeof(ActionTypeCatalog))]
    public void Spec_ScopeAndTargetsAreConsistent(string actionType)
    {
        var spec = ActionTypeCatalog.Spec(actionType);

        if (spec.Status == ActionTypeStatus.Reserved)
        {
            spec.Properties.ShouldBeEmpty();
            spec.TargetKinds.ShouldBeEmpty();
            return;
        }

        if (spec.Scope == ActionTypeScope.Step) spec.RunsOn.ShouldBe(ActionRunsOn.Server);
        if (spec.Scope == ActionTypeScope.Target) spec.TargetKinds.ShouldNotBeEmpty();
    }

    [Fact]
    public void ScopeMatchesTheHandlersExecutionScope()
    {
        foreach (var handler in ActionTypeCatalog.Handlers())
        {
            var expected = handler.ExecutionScope == ExecutionScope.StepLevel ? ActionTypeScope.Step : ActionTypeScope.Target;

            ActionTypeCatalog.Spec(handler.ActionType).Scope.ShouldBe(expected, handler.ActionType);
        }
    }

    // ── Examples (well-formed, declared keys only, required keys present) ──

    [Theory]
    [MemberData(nameof(ActionTypeCatalog.SpecTypes), MemberType = typeof(ActionTypeCatalog))]
    public void Example_UsesDeclaredKeys_WithWellFormedValues_AndEveryRequiredKey(string actionType)
    {
        var spec = ActionTypeCatalog.Spec(actionType);

        if (spec.Status == ActionTypeStatus.Reserved)
        {
            spec.Example.ShouldBeEmpty();
            return;
        }

        spec.Example.ShouldNotBeEmpty();

        foreach (var (key, value) in spec.Example)
        {
            var property = spec.Properties.SingleOrDefault(p => p.Key == key);

            property.ShouldNotBeNull($"{actionType} example uses undeclared key {key}");
            IsWellFormed(property, value).ShouldBeTrue($"{actionType} example value for {key} is not a valid {property.Type}: {value}");
        }

        foreach (var property in spec.Properties.Where(p => IsRequired(spec, p, spec.Example)))
            spec.Example.ContainsKey(property.Key).ShouldBeTrue($"{actionType} example omits required key {property.Key}");
    }

    private static void AssertPropertyShape(ActionTypeSpec spec, PropertySpec property)
    {
        var where = $"{spec.Type} {property.Key}";

        property.Key.ShouldStartWith("Squid.Action.", customMessage: where);
        property.Help.ShouldNotBeNullOrWhiteSpace(where);
        property.Help.Length.ShouldBeLessThanOrEqualTo(160, where);

        if (property.Type == ActionPropertyType.Enum) property.AllowedValues.ShouldNotBeEmpty(where);
        if (property.Type != ActionPropertyType.Enum) property.AllowedValues.ShouldBeNull(where);
        if (property.Aliases != null) property.Aliases.ShouldNotBeEmpty(where);
        if (property.AllowedValues != null) property.AllowedValues.ShouldAllBe(v => v.Label != v.Value, $"{where}: leave Label null when it equals Value");
        if (property.Default != null) IsWellFormed(property, property.Default).ShouldBeTrue($"{where} default '{property.Default}' is not a valid {property.Type}");
        if (property.Required == PropertyRequirement.When) AssertCondition(spec, property);
        if (property.Required != PropertyRequirement.When) property.RequiredWhen.ShouldBeNull(where);
    }

    private static void AssertCondition(ActionTypeSpec spec, PropertySpec property)
    {
        var (key, value) = ParseCondition(property.RequiredWhen);
        var other = spec.Properties.SingleOrDefault(p => p.Key == key);

        other.ShouldNotBeNull($"{spec.Type} {property.Key} is required when an undeclared key {key} is set");
        IsWellFormed(other, value).ShouldBeTrue($"{spec.Type} {property.Key} condition value '{value}' is not a valid {other.Type}");
    }

    private static bool IsRequired(ActionTypeSpec spec, PropertySpec property, IReadOnlyDictionary<string, string> values)
    {
        if (property.Required != PropertyRequirement.When) return property.Required == PropertyRequirement.Always;

        var (key, expected) = ParseCondition(property.RequiredWhen);
        var actual = values.TryGetValue(key, out var set) ? set : spec.Properties.Single(p => p.Key == key).Default;

        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Key, string Value) ParseCondition(string condition)
    {
        var separator = condition.IndexOf('=');

        return (condition[..separator], condition[(separator + 1)..]);
    }

    internal static bool IsWellFormed(PropertySpec property, string value) => property.Type switch
    {
        ActionPropertyType.Bool => value is "True" or "False",
        ActionPropertyType.Int => int.TryParse(value, out _),
        ActionPropertyType.Enum => property.AllowedValues.Any(v => v.Value == value),
        ActionPropertyType.Json => IsJson(value),
        _ => !string.IsNullOrWhiteSpace(value)
    };

    private static bool IsJson(string value)
    {
        try
        {
            using var _ = JsonDocument.Parse(value);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
