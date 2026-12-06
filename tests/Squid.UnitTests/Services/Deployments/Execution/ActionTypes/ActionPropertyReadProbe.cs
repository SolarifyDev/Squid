using System.Linq;
using System.Reflection;
using System.Text.Json;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Http;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// Finds the action property keys a handler reads at execution, without touching production code. Handlers read properties in many ways
/// (the <c>GetProperty</c> extension, LINQ over <c>Properties</c>, a dictionary copy in the Kubernetes generators), so a key counts as read
/// when giving it a value changes what <c>DescribeIntentAsync</c> produces: the intent as JSON, or the exception it throws.
///
/// <para>Every candidate key (each <c>Squid.Action.*</c> constant in Squid.Message and Squid.Core, and every key or alias any spec declares) is
/// tried with several probe values on several bases: the spec's example; the example plus every declared flag on; the example plus the
/// values other specs' examples give for keys this spec declares; and the example with each declared enum value. Undeclared candidates are
/// set all at once per base and probe value first, and tried one by one only when that changes the result.</para>
///
/// <para>OpenClaw handlers forward every <c>Squid.Action.OpenClaw.*</c> property into the intent untouched, so forwarding is not reading:
/// the forwarded parameters are left out of the intent comparison, and the reads are recorded where they happen, in
/// <c>OpenClawExecutionStrategy</c>, whose property dictionary is given a comparer that notes every key it is asked for.</para>
/// </summary>
internal static class ActionPropertyReadProbe
{
    private static readonly string[] Probes = ["True", "False", "0", "1", "3", "squid-probe", "{\"probe\":\"1\"}", "[{\"Name\":\"probe\"}]", "probe: 1"];

    /// <summary>Every <c>Squid.Action.*</c> key string the server knows: constants (prefixes ending in a dot are not keys) and all declared keys and aliases.</summary>
    internal static IReadOnlySet<string> CandidateKeys { get; } = BuildCandidateKeys();

    internal static IReadOnlySet<string> Declared(ActionTypeSpec spec) => spec.Properties.SelectMany(p => (p.Aliases ?? []).Prepend(p.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The keys the handler of <paramref name="spec"/>'s type (and, for OpenClaw, its execution strategy) reads.</summary>
    internal static IReadOnlySet<string> Reads(ActionTypeSpec spec)
    {
        var declared = Declared(spec);
        var reads = new HashSet<string>(StringComparer.Ordinal);

        foreach (var properties in Bases(spec))
        {
            var baseline = Run(spec.Type, properties);

            CollectDeclaredReads(spec.Type, properties, baseline, declared, reads);
            CollectUndeclaredReads(spec.Type, properties, baseline, declared, reads);
            reads.UnionWith(StrategyReads(spec.Type, properties));
        }

        return reads;
    }

    // ── Bases ──

    private static IEnumerable<IReadOnlyDictionary<string, string>> Bases(ActionTypeSpec spec)
    {
        var example = spec.Example.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);

        yield return example;
        yield return WithEveryFlagOn(spec, example);
        yield return WithOtherExamples(spec, example);

        foreach (var property in spec.Properties.Where(p => p.Type == ActionPropertyType.Enum))
        foreach (var value in property.AllowedValues)
            yield return With(example, property.Key, value.Value);
    }

    private static Dictionary<string, string> WithEveryFlagOn(ActionTypeSpec spec, IReadOnlyDictionary<string, string> example)
    {
        var properties = new Dictionary<string, string>(example, StringComparer.Ordinal);

        foreach (var flag in spec.Properties.Where(p => p.Type == ActionPropertyType.Bool && !example.ContainsKey(p.Key)))
            properties[flag.Key] = "True";

        return properties;
    }

    private static Dictionary<string, string> WithOtherExamples(ActionTypeSpec spec, IReadOnlyDictionary<string, string> example)
    {
        var properties = new Dictionary<string, string>(example, StringComparer.Ordinal);
        var declared = Declared(spec);

        foreach (var (key, value) in ActionTypeCatalog.Specs.SelectMany(s => s.Example).Where(kv => declared.Contains(kv.Key)))
            properties.TryAdd(key, value);

        return properties;
    }

    private static Dictionary<string, string> With(IReadOnlyDictionary<string, string> properties, string key, string value) => new(properties, StringComparer.Ordinal) { [key] = value };

    private static Dictionary<string, string> Without(IReadOnlyDictionary<string, string> properties, string key)
    {
        var copy = new Dictionary<string, string>(properties, StringComparer.Ordinal);

        copy.Remove(key);

        return copy;
    }

    // ── Intent probing ──

    private static void CollectDeclaredReads(string actionType, IReadOnlyDictionary<string, string> properties, string baseline, IReadOnlySet<string> declared, HashSet<string> reads)
    {
        foreach (var key in declared.Where(k => !reads.Contains(k) && Changes(actionType, properties, baseline, k)).ToList())
            reads.Add(key);
    }

    private static void CollectUndeclaredReads(string actionType, IReadOnlyDictionary<string, string> properties, string baseline, IReadOnlySet<string> declared, HashSet<string> reads)
    {
        foreach (var key in properties.Keys.Where(k => !declared.Contains(k) && !reads.Contains(k) && Changes(actionType, properties, baseline, k)).ToList())
            reads.Add(key);

        var undeclared = CandidateKeys.Where(k => !declared.Contains(k) && !properties.ContainsKey(k)).ToList();

        foreach (var probe in Probes)
        {
            var all = new Dictionary<string, string>(properties, StringComparer.Ordinal);

            foreach (var key in undeclared) all[key] = probe;

            if (Run(actionType, all) == baseline) continue;

            foreach (var key in undeclared.Where(k => !reads.Contains(k) && Run(actionType, With(properties, k, probe)) != baseline).ToList())
                reads.Add(key);
        }
    }

    private static bool Changes(string actionType, IReadOnlyDictionary<string, string> properties, string baseline, string key)
    {
        if (properties.ContainsKey(key) && Run(actionType, Without(properties, key)) != baseline) return true;

        return Probes.Any(probe => Run(actionType, With(properties, key, probe)) != baseline);
    }

    private static string Run(string actionType, IReadOnlyDictionary<string, string> properties)
    {
        try
        {
            var intent = DescribeIntent(actionType, properties);
            var compared = intent is OpenClawInvokeIntent openClaw ? openClaw with { Parameters = new Dictionary<string, string>() } : intent;

            return JsonSerializer.Serialize(compared, compared.GetType());
        }
        catch (Exception ex)
        {
            return $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private static ExecutionIntent DescribeIntent(string actionType, IReadOnlyDictionary<string, string> properties) => CreateHandler(actionType).DescribeIntentAsync(BuildContext(actionType, properties), CancellationToken.None).GetAwaiter().GetResult();

    // ── OpenClaw strategy recording ──

    private static IReadOnlySet<string> StrategyReads(string actionType, IReadOnlyDictionary<string, string> properties)
    {
        if (!actionType.StartsWith("Squid.OpenClaw.", StringComparison.Ordinal)) return new HashSet<string>();

        var intent = (OpenClawInvokeIntent)DescribeIntent(actionType, properties);
        var recorder = new RecordingComparer();
        var actionProperties = new Dictionary<string, string>(intent.Parameters, recorder);

        recorder.Reads.Clear();
        ExecuteStrategy(new ScriptExecutionRequest { ActionType = actionType, ActionProperties = actionProperties, Variables = OpenClawEndpointVariables(), Timeout = TimeSpan.FromMilliseconds(50) });

        return recorder.Reads;
    }

    private static void ExecuteStrategy(ScriptExecutionRequest request)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        try
        {
            new OpenClawExecutionStrategy(new Mock<ISquidHttpClientFactory>().Object).ExecuteScriptAsync(request, cts.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // The fake gateway answers nothing useful; only the keys the strategy asked for matter here.
        }
    }

    private static List<VariableDto> OpenClawEndpointVariables() =>
    [
        new() { Name = SpecialVariables.OpenClaw.BaseUrl, Value = "http://openclaw.invalid" },
        new() { Name = SpecialVariables.OpenClaw.GatewayToken, Value = "probe-gateway" },
        new() { Name = SpecialVariables.OpenClaw.HooksToken, Value = "probe-hooks" }
    ];

    private sealed class RecordingComparer : IEqualityComparer<string>
    {
        public HashSet<string> Reads { get; } = new(StringComparer.Ordinal);

        public bool Equals(string x, string y) => string.Equals(x, y, StringComparison.Ordinal);

        public int GetHashCode(string key)
        {
            Reads.Add(key);

            return StringComparer.Ordinal.GetHashCode(key);
        }
    }

    // ── Handler and context ──

    private static readonly Lazy<IReadOnlyDictionary<string, Type>> HandlerTypes = new(() => ActionTypeCatalog.Handlers().ToDictionary(h => h.ActionType, h => h.GetType(), StringComparer.OrdinalIgnoreCase));

    private static IActionHandler CreateHandler(string actionType)
    {
        var ctor = HandlerTypes.Value[actionType].GetConstructors().OrderByDescending(c => c.GetParameters().Length).First();

        return (IActionHandler)ctor.Invoke(ctor.GetParameters().Select(p => Argument(p.ParameterType)).ToArray());
    }

    /// <summary>All YAML generators for the containers handler; a loose mock (null answers) for any other service, so feed lookups find nothing.</summary>
    private static object Argument(Type type)
    {
        if (type == typeof(IEnumerable<IActionYamlGenerator>)) return YamlGenerators();
        if (type.IsInterface) return ((Mock)Activator.CreateInstance(typeof(Mock<>).MakeGenericType(type))).Object;

        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }

    private static IActionYamlGenerator[] YamlGenerators() => typeof(IActionYamlGenerator).Assembly.GetTypes()
        .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IActionYamlGenerator).IsAssignableFrom(t))
        .Select(t => (IActionYamlGenerator)Activator.CreateInstance(t))
        .ToArray();

    private static ActionExecutionContext BuildContext(string actionType, IReadOnlyDictionary<string, string> properties)
    {
        var action = new DeploymentActionDto { Id = 1, StepId = 1, Name = "probe-action", ActionType = actionType, Properties = properties.Select(kv => new DeploymentActionPropertyDto { ActionId = 1, PropertyName = kv.Key, PropertyValue = kv.Value }).ToList() };

        return new ActionExecutionContext
        {
            Step = new DeploymentStepDto { Id = 1, Name = "probe-step" },
            Action = action,
            Variables = [new VariableDto { Name = "Squid.Environment.Name", Value = "Production" }, new VariableDto { Name = "Squid.Project.Name", Value = "Orders" }],
            ReleaseVersion = "1.0.0",
            SelectedPackages = SelectedPackages(action.Name, properties)
        };
    }

    private static List<SelectedPackageDto> SelectedPackages(string actionName, IReadOnlyDictionary<string, string> properties)
    {
        if (!properties.TryGetValue(SpecialVariables.Action.PackageId, out var packageId) || string.IsNullOrWhiteSpace(packageId)) return [];

        return [new SelectedPackageDto { ActionName = actionName, PackageReferenceName = packageId, Version = "1.0.0" }];
    }

    // ── Candidates ──

    private static IReadOnlySet<string> BuildCandidateKeys()
    {
        var constants = new[] { typeof(SpecialVariables).Assembly, typeof(IActionHandler).Assembly }
            .SelectMany(a => a.GetTypes())
            .SelectMany(t => t.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue());

        var declared = ActionTypeCatalog.Specs.SelectMany(Declared);

        return constants.Concat(declared).Where(k => k != null && k.StartsWith("Squid.Action.", StringComparison.Ordinal) && !k.EndsWith('.')).ToHashSet(StringComparer.Ordinal);
    }
}
