using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Tentacle.Handlers;
using Squid.Core.Services.Http.Clients;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The schemas cannot be forgotten or drift from what reads the values: every Json/Yaml property has one; a model-backed schema is the
/// model's shape; a hand-declared one names only the parser's own keys; a value built from a schema (every key it lists filled) goes through
/// the real parser without being dropped; a value the schema refuses for its type is one the parser drops; every example passes.
/// </summary>
public class PropertySchemaGuardTests
{
    private static IEnumerable<PropertySpec> AllProperties => ActionTypeCatalog.Specs.SelectMany(s => s.Properties).Concat(StepCommonPropertySpecs.All);

    // ── Coverage ────────────────────────────────────────────────────────────

    [Fact]
    public void EveryJsonAndYamlProperty_HasASchema_AndNoOtherPropertyHasOne()
    {
        AllProperties.Where(p => p.Type is ActionPropertyType.Json or ActionPropertyType.Yaml && p.JsonSchema == null).Select(p => p.Key).ShouldBeEmpty("give every Json/Yaml property a schema (PropertySchemas / KubernetesPropertySchemas)");
        AllProperties.Where(p => p.Type is not (ActionPropertyType.Json or ActionPropertyType.Yaml) && p.JsonSchema != null).Select(p => p.Key).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(ActionTypeCatalog.SpecTypes), MemberType = typeof(ActionTypeCatalog))]
    public void EveryExampleValue_MatchesItsSchema(string actionType)
    {
        var spec = ActionTypeCatalog.Spec(actionType);

        foreach (var (key, value) in spec.Example)
        {
            if (spec.Properties.Single(p => p.Key == key) is not { JsonSchema: { } schema, Type: ActionPropertyType.Json }) continue;

            using var document = JsonDocument.Parse(value);

            PropertySchemaChecker.CheckJson(schema, document.RootElement).ShouldBeEmpty(key);
        }
    }

    // ── Written with $defs ──────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(ActionTypeCatalog.SpecTypes), MemberType = typeof(ActionTypeCatalog))]
    public void EverySchema_WritesEachNamedShapeOnce_AndReadsBackToTheSameSchema(string actionType)
    {
        foreach (var property in ActionTypeCatalog.Spec(actionType).Properties.Where(p => p.JsonSchema != null))
        {
            var written = JsonSerializer.Serialize(property);
            var read = JsonSerializer.Deserialize<PropertySpec>(written);

            JsonSerializer.Serialize(read).ShouldBe(written, property.Key);
            Regex.Matches(written, "\"\\$defs\"").Count.ShouldBeLessThanOrEqualTo(1, property.Key);
        }
    }

    [Fact]
    public void TheContainersSchema_RefersToItsRepeatedShapes()
    {
        var written = JsonSerializer.SerializeToNode(ActionTypeCatalog.Property(SpecialVariables.ActionTypes.KubernetesDeployContainers, KubernetesProperties.Containers))!["JsonSchema"]!;

        written["$defs"]!.AsObject().Select(d => d.Key).ShouldBe(["EnvVarSource", "Probe", "LifecycleHook", "ExecAction", "HttpGetAction", "TcpSocketAction"], ignoreOrder: true);
        written["items"]!["properties"]!["LivenessProbe"]!["$ref"]!.GetValue<string>().ShouldBe("#/$defs/Probe");
    }

    // ── Model-backed schemas are the model ──────────────────────────────────

    [Fact]
    public void HelmValueSources_IsTheHandlersModel_AsItsDeserializerReadsIt()
    {
        var item = HelmUpgradeActionTypeDescriptor.ValueSourcesSchema.Items;

        item.Properties.Keys.ShouldBe(typeof(HelmUpgradeActionHandler.HelmValueSource).GetProperties().Select(p => p.Name));
        item.CaseInsensitive.ShouldBe(HelmUpgradeActionHandler.ValueSourceJson.PropertyNameCaseInsensitive);
        item.Properties["Type"].Enum.ShouldBe(new object[] { HelmUpgradeActionHandler.HelmValueSource.InlineYaml, HelmUpgradeActionHandler.HelmValueSource.KeyValues });
        ActionTypeCatalog.Property(SpecialVariables.ActionTypes.HelmChartUpgrade, KubernetesHelmProperties.ValueSources).JsonSchema.ShouldBeSameAs(HelmUpgradeActionTypeDescriptor.ValueSourcesSchema);
    }

    [Theory]
    [InlineData(SpecialVariables.ActionTypes.OpenClawFetchResult, SpecialVariables.OpenClaw.PropFieldMappings, typeof(FieldMapping))]
    [InlineData(SpecialVariables.ActionTypes.OpenClawChatCompletion, SpecialVariables.OpenClaw.PropMessagesJson, typeof(OpenClawChatMessage))]
    public void OpenClawLists_AreTheirModels_AsTheirDeserializerReadsThem(string actionType, string key, Type model)
    {
        var item = ActionTypeCatalog.Property(actionType, key).JsonSchema.Items;

        item.Properties.Keys.ShouldBe(model.GetProperties().Select(p => p.Name));
        item.CaseInsensitive.ShouldBe(OpenClawExecutionStrategy.ModelJson.PropertyNameCaseInsensitive);
    }

    [Fact]
    public void FromModel_HonoursJsonPropertyName_TheNamingPolicy_AndCollections()
    {
        var schema = PropertySchemas.FromModel(typeof(Sample), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

        schema.Properties.Keys.ShouldBe(["renamed", "count", "tags", "map", "child"]);
        schema.CaseInsensitive.ShouldBeFalse();
        schema.Properties["count"].Type.ShouldBe("integer");
        schema.Properties["tags"].Items.Type.ShouldBe("string");
        schema.Properties["map"].Values.Type.ShouldBe("boolean");
        schema.Properties["child"].Properties.Keys.ShouldBe(["flag"]);
    }

    private sealed class Sample
    {
        [System.Text.Json.Serialization.JsonPropertyName("renamed")]
        public string Name { get; set; }

        public int Count { get; set; }

        public List<string> Tags { get; set; }

        public Dictionary<string, bool> Map { get; set; }

        public Inner Child { get; set; }
    }

    private sealed class Inner
    {
        public bool Flag { get; set; }
    }

    // ── Hand-declared schemas name only what the readers read ───────────────

    // Payload constants that are not JSON keys of a property value: resource quantities are free map keys, a readiness gate is written from a
    // comma-separated string property.
    private static readonly string[] NotJsonKeys = ["KubernetesContainerResourcePayloadProperties.Cpu", "KubernetesContainerResourcePayloadProperties.Memory", "KubernetesReadinessGatePayloadProperties.ConditionType"];

    [Fact]
    public void KubernetesSchemas_NameOnlyPayloadConstants_AndEveryPayloadConstantIsInASchema()
    {
        var constants = PayloadConstants().ToList();
        var schemaKeys = ActionTypeCatalog.Specs.Where(s => s.Category == ActionTypeCategory.Kubernetes).SelectMany(s => s.Properties).Select(p => p.JsonSchema).Where(s => s != null).SelectMany(KeysOf).ToHashSet();

        schemaKeys.Except(constants.Select(c => c.Value)).ShouldBeEmpty("a Kubernetes schema key must be one of the parser's Kubernetes*PayloadProperties constants");
        constants.Where(c => !NotJsonKeys.Contains(c.Name) && !schemaKeys.Contains(c.Value)).Select(c => c.Name).ShouldBeEmpty("a payload key the parser reads is missing from the schemas");
    }

    [Fact]
    public void IisBindings_AreWhatTheScriptReadsOfEachBinding()
    {
        using var stream = typeof(IISDeployScriptBuilder).Assembly.GetManifestResourceStream("Squid.Core.Resources.Deploy.IIS.DeployToIISWebSite.ps1");
        var script = new StreamReader(stream!).ReadToEnd();

        // bindingInformation and sslFlags are read of the bindings the script builds itself, not of the input.
        var read = Regex.Matches(script, @"\$binding\.([A-Za-z]+)").Select(m => m.Groups[1].Value).Except(["bindingInformation", "sslFlags"]).ToHashSet();

        IISDeployActionTypeDescriptor.BindingsSchema.Items.Properties.Keys.ShouldBe(read, ignoreOrder: true);
    }

    // ── Values built from the schemas go through the real parsers ───────────

    [Fact]
    public void EveryContainerKey_TheSchemaLists_IsReadByTheParser()
    {
        var container = KubernetesPropertyParser.ParseContainers(Props(KubernetesProperties.Containers, Fill(KubernetesPropertySchemas.Containers))).ShouldHaveSingleItem();

        container.Ports.ShouldNotBeEmpty();
        container.ResourcesRequests.ShouldNotBeEmpty();
        container.ResourcesLimits.ShouldNotBeEmpty();
        container.VolumeMounts.ShouldNotBeEmpty();
        container.EnvironmentVariables.ShouldNotBeEmpty();
        container.ConfigMapEnvVariables.ShouldNotBeEmpty();
        container.SecretEnvVariables.ShouldNotBeEmpty();
        container.FieldRefEnvVariables.ShouldNotBeEmpty();
        container.ConfigMapEnvFromSource.ShouldNotBeEmpty();
        container.SecretEnvFromSource.ShouldNotBeEmpty();
        container.LivenessProbe.ShouldNotBeNull();
        container.ReadinessProbe.ShouldNotBeNull();
        container.StartupProbe.ShouldNotBeNull();
        container.SecurityContext.Capabilities.ShouldNotBeNull();
        container.SecurityContext.SeLinuxOptions.ShouldNotBeNull();
        container.Lifecycle.PostStart.ShouldNotBeNull();
        container.Lifecycle.PreStop.ShouldNotBeNull();
        container.Command.ShouldNotBeEmpty();
        container.Args.ShouldNotBeEmpty();
        container.ImagePullPolicy.ShouldNotBeNull();
    }

    [Fact]
    public void VolumesServicePortsAndStringMaps_TheSchemaDescribes_AreReadByTheParser()
    {
        KubernetesPropertyParser.ParseVolumes(Props(KubernetesProperties.CombinedVolumes, Fill(KubernetesPropertySchemas.Volumes))).ShouldHaveSingleItem().Items.ShouldNotBeEmpty();
        KubernetesPropertyParser.ParseServicePorts(Props(KubernetesProperties.ServicePorts, Fill(KubernetesPropertySchemas.ServicePorts))).ShouldHaveSingleItem();

        foreach (var form in KubernetesPropertySchemas.StringMap.AnyOf)
            KubernetesPropertyParser.ParseStringDictionaryProperty(Props(KubernetesProperties.PodAnnotations, Fill(form)), KubernetesProperties.PodAnnotations).ShouldNotBeEmpty(form.Type);
    }

    [Fact]
    public void IngressAndSecret_TheSchemaDescribes_AreWrittenByTheirGenerators()
    {
        var ingress = new IngressResourceGenerator().Generate(Props((KubernetesProperties.IngressRules, Fill(KubernetesPropertySchemas.IngressRules)), (KubernetesProperties.IngressTlsCertificates, Fill(KubernetesPropertySchemas.IngressTls))));

        ingress.ShouldContain("service:");
        ingress.ShouldContain("hosts:");

        foreach (var form in KubernetesPropertySchemas.StringMap.AnyOf)
            new SecretResourceGenerator().CanGenerate(Props((KubernetesProperties.SecretName, "s"), (KubernetesProperties.SecretValues, Fill(form)))).ShouldBeTrue(form.Type);
    }

    [Fact]
    public void PodKeys_TheSchemaDescribes_AreWrittenToThePodSpec()
    {
        var keys = new[] { KubernetesProperties.DnsConfigOptions, KubernetesProperties.PodSecuritySysctls, KubernetesProperties.PodSecurityImagePullSecrets, KubernetesProperties.HostAliases, KubernetesProperties.Tolerations, KubernetesProperties.NodeAffinity };
        var properties = Props(KubernetesProperties.Containers, Fill(KubernetesPropertySchemas.Containers));

        foreach (var key in keys) properties[key] = Fill(ActionTypeCatalog.Property(SpecialVariables.ActionTypes.KubernetesDeployContainers, key).JsonSchema);

        properties[KubernetesProperties.NodeAffinity] = "{\"requiredDuringSchedulingIgnoredDuringExecution\":{}}";

        var sb = new StringBuilder();
        PodTemplateYamlBuilder.AppendPodTemplate(sb, properties, new Dictionary<string, string> { ["app"] = "a" }, "  ");
        var yaml = sb.ToString();

        foreach (var written in new[] { "dnsConfig:", "sysctls:", "imagePullSecrets:", "hostAliases:", "tolerations:", "nodeAffinity:" }) yaml.ShouldContain(written);
    }

    // ── Lifecycle hooks: both forms the parser reads ────────────────────────

    [Theory]
    [InlineData("{\"type\":\"exec\",\"command\":[\"sleep\",\"5\"]}", "exec")]
    [InlineData("{\"type\":\"httpGet\",\"path\":\"/stop\",\"port\":\"80\"}", "httpGet")]
    [InlineData("{\"type\":\"tcpSocket\",\"port\":\"80\"}", "tcpSocket")]
    [InlineData("{\"type\":\"exec\",\"exec\":{\"command\":\"sleep 5\"}}", "exec")]
    [InlineData("{\"type\":\"httpGet\",\"httpGet\":{\"path\":\"/stop\",\"port\":\"80\",\"scheme\":\"HTTP\",\"host\":\"\",\"httpHeaders\":[]}}", "httpGet")]
    [InlineData("{\"type\":\"tcpSocket\",\"tcpSocket\":{\"host\":\"\",\"port\":\"80\"}}", "tcpSocket")]
    [InlineData("{\"httpGet\":{\"path\":\"/stop\",\"port\":\"80\"}}", "httpGet")]
    public void EveryLifecycleForm_TheSchemaTakes_ReachesBothHooks(string hook, string kind)
    {
        var json = $"[{{\"Name\":\"web\",\"Image\":\"nginx\",\"Lifecycle\":{{\"postStart\":{hook},\"preStop\":{hook}}}}}]";
        using var document = JsonDocument.Parse(json);

        PropertySchemaChecker.CheckJson(KubernetesPropertySchemas.Containers, document.RootElement).ShouldBeEmpty();

        var lifecycle = KubernetesPropertyParser.ParseContainers(Props(KubernetesProperties.Containers, json)).ShouldHaveSingleItem().Lifecycle;

        foreach (var handler in new[] { lifecycle.PostStart, lifecycle.PreStop })
        {
            handler.ShouldNotBeNull(hook);
            (kind switch { "exec" => (object)handler.Exec, "httpGet" => handler.HttpGet, _ => handler.TcpSocket }).ShouldNotBeNull(hook);
        }
    }

    [Theory]
    [InlineData("{\"path\":\"/stop\",\"port\":\"80\"}")]
    [InlineData("{\"type\":\"grpc\",\"port\":\"80\"}")]
    public void ALifecycleHookInNeitherForm_IsRefused_AndTheParserDropsIt(string hook)
    {
        var json = $"[{{\"Name\":\"web\",\"Image\":\"nginx\",\"Lifecycle\":{{\"preStop\":{hook}}}}}]";
        using var document = JsonDocument.Parse(json);

        PropertySchemaChecker.CheckJson(KubernetesPropertySchemas.Containers, document.RootElement).ShouldNotBeEmpty();
        KubernetesPropertyParser.ParseContainers(Props(KubernetesProperties.Containers, json)).ShouldHaveSingleItem().Lifecycle.ShouldBeNull();
    }

    [Fact]
    public void TheEditorsNestedHttpGetHook_ReachesTheGeneratedYaml()
    {
        var json = "[{\"Name\":\"web\",\"Image\":\"nginx\",\"Lifecycle\":{\"preStop\":{\"type\":\"httpGet\",\"httpGet\":{\"path\":\"/drain\",\"port\":\"8080\",\"scheme\":\"HTTP\",\"host\":\"\",\"httpHeaders\":[]}}}}]";
        var sb = new StringBuilder();

        PodTemplateYamlBuilder.AppendContainerYaml(sb, "  ", KubernetesPropertyParser.ParseContainers(Props(KubernetesProperties.Containers, json)).ShouldHaveSingleItem());

        var yaml = sb.ToString();

        yaml.ShouldContain("lifecycle:");
        yaml.ShouldContain("preStop:");
        yaml.ShouldContain("httpGet:");
        yaml.ShouldContain("/drain");
        yaml.ShouldContain("8080");
    }

    // ── What the schema refuses for its type, the parser drops ──────────────

    [Theory]
    [InlineData("{\"Name\":\"web\",\"Image\":\"nginx\",\"Ports\":[{\"key\":\"http\",\"value\":80}]}", "/0/Ports/0/value")]
    [InlineData("{\"Name\":\"web\",\"Image\":\"nginx\",\"Resources\":{\"limits\":{\"cpu\":1}}}", "/0/Resources/limits/cpu")]
    [InlineData("{\"Name\":\"web\",\"Image\":\"nginx\",\"LivenessProbe\":{\"initialDelaySeconds\":5}}", "/0/LivenessProbe/initialDelaySeconds")]
    [InlineData("{\"Name\":\"web\",\"Image\":\"nginx\",\"IsInitContainer\":true}", "/0/IsInitContainer")]
    [InlineData("{\"Name\":\"web\",\"image\":\"nginx\"}", "/0/image")]
    public void AContainerTheSchemaRefuses_IsOneTheParserDrops(string container, string pointer)
    {
        using var document = JsonDocument.Parse($"[{container}]");

        PropertySchemaChecker.CheckJson(KubernetesPropertySchemas.Containers, document.RootElement).ShouldContain(v => v.Pointer == pointer);
        KubernetesPropertyParser.ParseContainers(Props(KubernetesProperties.Containers, $"[{container}]")).ShouldBeEmpty("the whole Containers value is dropped at deploy time");
    }

    // ── What the editor saves passes ────────────────────────────────────────

    // The shape SquidWeb's containers editor saves (serializeContainers): no warning for a person saving from the UI.
    private const string EditorContainers = "[{\"Name\":\"web\",\"Image\":\"\",\"PackageId\":\"acme/web\",\"FeedId\":\"3\",\"CreateFeedSecrets\":\"False\",\"IsInitContainer\":\"False\",\"ImagePullPolicy\":\"\",\"TerminationMessagePath\":\"\",\"TerminationMessagePolicy\":\"File\",\"Command\":[],\"Args\":[],"
        + "\"Ports\":[{\"key\":\"http\",\"value\":\"80\",\"option\":\"TCP\"}],\"Resources\":{\"requests\":{\"cpu\":\"250m\"},\"limits\":{}},\"VolumeMounts\":[{\"key\":\"cfg\",\"value\":\"/etc/cfg\",\"option\":\"\"}],"
        + "\"EnvironmentVariables\":[{\"key\":\"A\",\"value\":\"1\"}],\"ConfigMapEnvironmentVariables\":[{\"key\":\"B\",\"value\":\"cm\",\"option\":\"b\",\"optional\":\"True\"}],\"SecretEnvironmentVariables\":[],\"FieldRefEnvironmentVariables\":[{\"key\":\"POD\",\"value\":\"metadata.name\"}],"
        + "\"ConfigMapEnvFromSource\":[{\"key\":\"cm\",\"value\":\"\",\"option\":\"False\"}],\"SecretEnvFromSource\":[],"
        + "\"LivenessProbe\":{\"type\":\"httpGet\",\"initialDelaySeconds\":\"5\",\"periodSeconds\":\"10\",\"httpGet\":{\"path\":\"/\",\"port\":\"80\",\"scheme\":\"HTTP\",\"host\":\"\",\"httpHeaders\":[]}},\"ReadinessProbe\":{\"type\":\"exec\",\"exec\":{\"command\":\"cat\\n/tmp/ok\"}},\"StartupProbe\":{},"
        + "\"Lifecycle\":{\"preStop\":{\"type\":\"exec\",\"command\":\"sleep 5\"}},\"SecurityContext\":{\"runAsUser\":\"1000\",\"runAsNonRoot\":\"True\",\"capabilities\":{\"add\":[],\"drop\":[\"ALL\"]}}}]";

    [Fact]
    public void WhatTheContainersEditorSaves_MatchesTheSchema()
    {
        using var document = JsonDocument.Parse(EditorContainers);

        PropertySchemaChecker.CheckJson(KubernetesPropertySchemas.Containers, document.RootElement).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(KubernetesProperties.ServicePorts, "[{\"port\":80,\"name\":\"http\",\"targetPort\":\"web\",\"nodePort\":30080,\"protocol\":\"TCP\"}]")]
    [InlineData(KubernetesProperties.IngressRules, "[{\"host\":\"a.example\",\"paths\":[{\"path\":\"/\",\"pathType\":\"Prefix\",\"serviceName\":\"web\",\"servicePort\":80}]}]")]
    [InlineData(KubernetesProperties.CombinedVolumes, "[{\"Name\":\"cfg\",\"Type\":\"ConfigMap\",\"ReferenceName\":\"\",\"ResourceNameMode\":\"LinkedResource\",\"Items\":[{\"key\":\"a\",\"path\":\"a\"}]}]")]
    [InlineData(KubernetesProperties.PodAnnotations, "[{\"Key\":\"a\",\"Value\":\"1\"}]")]
    [InlineData(KubernetesProperties.Tolerations, "[{\"key\":\"k\",\"operator\":\"Exists\",\"value\":\"\",\"effect\":\"NoSchedule\"}]")]
    [InlineData(KubernetesProperties.HostAliases, "[{\"ip\":\"10.0.0.1\",\"hostnames\":[\"a\"]}]")]
    public void WhatTheEditorSaves_ForOtherKeys_MatchesTheSchema(string key, string value)
    {
        using var document = JsonDocument.Parse(value);

        PropertySchemaChecker.CheckJson(ActionTypeCatalog.Property(SpecialVariables.ActionTypes.KubernetesDeployContainers, key).JsonSchema, document.RootElement).ShouldBeEmpty();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static IEnumerable<(string Name, string Value)> PayloadConstants() => typeof(KubernetesPropertySchemas).Assembly.GetTypes()
        .Where(t => t.Name.StartsWith("Kubernetes", StringComparison.Ordinal) && t.Name.EndsWith("PayloadProperties", StringComparison.Ordinal))
        .SelectMany(t => t.GetFields(BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => ($"{t.Name}.{f.Name}", (string)f.GetRawConstantValue())));

    private static IEnumerable<string> KeysOf(PropertySchema schema)
    {
        if (schema == null) return [];

        var nested = new[] { schema.Items, schema.Values }.Concat(schema.AnyOf ?? []).Concat(schema.Properties?.Values ?? Enumerable.Empty<PropertySchema>());

        return (schema.Properties?.Keys ?? Enumerable.Empty<string>()).Concat(schema.Required ?? []).Concat(nested.SelectMany(KeysOf));
    }

    /// <summary>A value with every key the schema lists: a string "1" (a number in a string, and a name), 1, true, the first enum value, the first alternative.</summary>
    private static string Fill(PropertySchema schema) => FillNode(schema).ToJsonString();

    private static JsonNode FillNode(PropertySchema schema)
    {
        if (schema.Enum is { Count: > 0 }) return JsonSerializer.SerializeToNode(schema.Enum[0]);

        if (schema.Type == null && schema.AnyOf is { Count: > 0 }) return FillNode(schema.AnyOf[0]);

        return schema.Type switch
        {
            "array" => new JsonArray(FillNode(schema.Items ?? new PropertySchema { Type = "string" })),
            "object" when schema.Values != null => new JsonObject { ["k"] = FillNode(schema.Values) },
            "object" => new JsonObject((schema.Properties ?? new Dictionary<string, PropertySchema>()).Select(p => KeyValuePair.Create(p.Key, FillNode(p.Value)))),
            "integer" => JsonValue.Create(1),
            "boolean" => JsonValue.Create(true),
            _ => JsonValue.Create("1")
        };
    }

    private static Dictionary<string, string> Props(string key, string value) => Props((key, value));

    private static Dictionary<string, string> Props(params (string Key, string Value)[] values) => values.ToDictionary(v => v.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
}
