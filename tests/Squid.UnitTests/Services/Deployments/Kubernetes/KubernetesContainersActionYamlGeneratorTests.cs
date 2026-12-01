using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Message.Models.Deployments.Process;
using YamlDotNet.RepresentationModel;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

public class KubernetesContainersActionYamlGeneratorTests
{
    private readonly KubernetesContainersActionYamlGenerator _generator = new();

    // === CanHandle ===

    [Fact]
    public void CanHandle_CorrectActionType_ReturnsTrue()
    {
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        _generator.CanHandle(action).ShouldBeTrue();
    }

    [Fact]
    public void CanHandle_CaseInsensitive_ReturnsTrue()
    {
        var action = new DeploymentActionDto { ActionType = "squid.kubernetesdeploycontainers" };
        _generator.CanHandle(action).ShouldBeTrue();
    }

    [Fact]
    public void CanHandle_WrongActionType_ReturnsFalse()
    {
        var action = new DeploymentActionDto { ActionType = "Squid.Script" };
        _generator.CanHandle(action).ShouldBeFalse();
    }

    [Fact]
    public void CanHandle_NullAction_ReturnsFalse()
    {
        _generator.CanHandle(null).ShouldBeFalse();
    }

    // === GenerateAsync — Frontend scenario (Deployment + Service + ConfigMap with volumes) ===

    [Fact]
    public async Task GenerateAsync_FrontendWithVolumes_GeneratesThreeYamlFiles()
    {
        var (step, action) = CreateFrontendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotBeNull();
        result.Count.ShouldBe(3);
        result.ShouldContainKey("deployment.yaml");
        result.ShouldContainKey("service.yaml");
        result.ShouldContainKey("configmap.yaml");
    }

    [Fact]
    public async Task GenerateAsync_FrontendDeploymentYaml_ContainsExpectedFields()
    {
        var (step, action) = CreateFrontendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("name: \"postboyweb-deployment\"");
        yaml.ShouldContain("namespace: \"postboyweb-namespace\"");
        yaml.ShouldContain("replicas: 1");
        yaml.ShouldContain("image: \"nginx:1.25\"");
        yaml.ShouldContain("containerPort: 80");
        yaml.ShouldContain("volumeMounts:");
    }

    [Fact]
    public async Task GenerateAsync_FrontendServiceYaml_ContainsExpectedFields()
    {
        var (step, action) = CreateFrontendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["service.yaml"]);

        yaml.ShouldContain("kind: Service");
        yaml.ShouldContain("name: \"postboyweb-service\"");
        yaml.ShouldContain("type: \"ClusterIP\"");
        yaml.ShouldContain("port: 8000");
        yaml.ShouldContain("targetPort: 80");
    }

    [Fact]
    public async Task GenerateAsync_FrontendConfigMapYaml_ContainsExpectedFields()
    {
        var (step, action) = CreateFrontendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);

        yaml.ShouldContain("kind: ConfigMap");
        yaml.ShouldContain("name: \"postboyweb-config\"");
        yaml.ShouldContain("\"appsettings.json\"");
        yaml.ShouldContain("ApiBaseUrl");
    }

    // === GenerateAsync — Backend scenario (envFrom + no volumes) ===

    [Fact]
    public async Task GenerateAsync_BackendWithEnvFrom_GeneratesThreeYamlFiles()
    {
        var (step, action) = CreateBackendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotBeNull();
        result.Count.ShouldBe(3);
        result.ShouldContainKey("deployment.yaml");
        result.ShouldContainKey("service.yaml");
        result.ShouldContainKey("configmap.yaml");
    }

    [Fact]
    public async Task GenerateAsync_BackendDeploymentYaml_ContainsExpectedFields()
    {
        var (step, action) = CreateBackendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("name: \"squid-api-deployment\"");
        yaml.ShouldContain("namespace: \"squid-backend-namespace\"");
        yaml.ShouldContain("replicas: 2");
        yaml.ShouldContain("image: \"repo/squid-api:1.0\"");
        yaml.ShouldContain("containerPort: 8080");
        yaml.ShouldContain("envFrom:");
        yaml.ShouldContain("\"squid-api-config-variables\"");
    }

    [Fact]
    public async Task GenerateAsync_BackendServiceYaml_ContainsExpectedFields()
    {
        var (step, action) = CreateBackendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["service.yaml"]);

        yaml.ShouldContain("kind: Service");
        yaml.ShouldContain("name: \"squid-api-service\"");
        yaml.ShouldContain("type: \"ClusterIP\"");
        yaml.ShouldContain("port: 8080");
        yaml.ShouldContain("targetPort: 8080");
    }

    [Fact]
    public async Task GenerateAsync_BackendConfigMapYaml_ContainsExpectedFields()
    {
        var (step, action) = CreateBackendScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);

        yaml.ShouldContain("kind: ConfigMap");
        yaml.ShouldContain("name: \"squid-api-config-variables\"");
        yaml.ShouldContain("\"ConnectionStrings__DefaultConnection\"");
        yaml.ShouldContain("Host=example;Database=example;User Id=example;Password=example;");
    }

    // === Edge cases ===

    [Fact]
    public async Task GenerateAsync_WrongActionType_ReturnsEmpty()
    {
        var action = new DeploymentActionDto { ActionType = "Squid.Unknown" };
        var step = new DeploymentStepDto { Id = 1, Name = "test" };

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldBeEmpty();
    }

    [Fact]
    public async Task GenerateAsync_NoContainers_NoDeploymentYaml()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        action.Properties.Add(new DeploymentActionPropertyDto
        {
            PropertyName = "Squid.Action.KubernetesContainers.DeploymentName",
            PropertyValue = "test-deploy"
        });

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotContainKey("deployment.yaml");
    }

    [Fact]
    public async Task GenerateAsync_NoServiceName_NoServiceYaml()
    {
        var (step, action) = CreateMinimalDeploymentScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldContainKey("deployment.yaml");
        result.ShouldNotContainKey("service.yaml");
    }

    [Fact]
    public async Task GenerateAsync_NoConfigMapName_NoConfigMapYaml()
    {
        var (step, action) = CreateMinimalDeploymentScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotContainKey("configmap.yaml");
    }

    // === Deployment defaults and options ===

    [Fact]
    public async Task GenerateAsync_NoNamespace_DefaultsToDefault()
    {
        var (step, action) = CreateMinimalDeploymentScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("namespace: \"default\"");
    }

    [Fact]
    public async Task GenerateAsync_FallbackNamespace_UsesKubernetesNamespace()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.Kubernetes.Namespace", "fallback-ns");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("namespace: \"fallback-ns\"");
    }

    [Fact]
    public async Task GenerateAsync_NoDeploymentName_FallsBackToActionName()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto
        {
            ActionType = "Squid.KubernetesDeployContainers",
            Name = "my-action-name"
        };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers",
            """[{ "Name": "app", "Image": "nginx", "Ports": [{ "key": "http", "value": "80", "option": "TCP" }] }]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("name: \"my-action-name\"");
    }

    [Fact]
    public async Task GenerateAsync_NoDeploymentStyle_DefaultsToRollingUpdate()
    {
        var (step, action) = CreateMinimalDeploymentScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("type: RollingUpdate");
    }

    [Fact]
    public async Task GenerateAsync_InvalidReplicas_DefaultsToOne()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.Replicas", "abc");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("replicas: 1");
    }

    // === Container defaults ===

    [Fact]
    public async Task GenerateAsync_ContainerNoImage_NoDeploymentYaml()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers",
            """[{ "Name": "app", "Ports": [{ "key": "http", "value": "80", "option": "TCP" }] }]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotContainKey("deployment.yaml");
    }

    [Fact]
    public async Task GenerateAsync_ContainerPackageIdFallback_UsesPackageId()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers",
            """[{ "Name": "app", "PackageId": "myregistry/myapp", "Ports": [{ "key": "http", "value": "80", "option": "TCP" }] }]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("image: \"myregistry/myapp\"");
    }

    [Fact]
    public async Task GenerateAsync_ContainerEmptyName_DefaultsToContainer()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers",
            """[{ "Name": "", "Image": "nginx", "Ports": [{ "key": "http", "value": "80", "option": "TCP" }] }]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("- name: \"container\"");
    }

    // === Probes ===

    [Fact]
    public async Task GenerateAsync_LivenessProbe_HttpGet_GeneratesYaml()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[{
  "Name": "app", "Image": "nginx",
  "Ports": [{ "key": "http", "value": "80", "option": "TCP" }],
  "LivenessProbe": {
    "httpGet": { "path": "/health", "port": "80", "scheme": "HTTP" },
    "initialDelaySeconds": "10",
    "periodSeconds": "30"
  }
}]
""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("livenessProbe:");
        yaml.ShouldContain("httpGet:");
        yaml.ShouldContain("\"path\": \"/health\"");
        yaml.ShouldContain("port: 80");
        yaml.ShouldContain("initialDelaySeconds: 10");
        yaml.ShouldContain("periodSeconds: 30");
    }

    [Fact]
    public async Task GenerateAsync_ReadinessProbe_Exec_GeneratesYaml()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[{
  "Name": "app", "Image": "nginx",
  "Ports": [{ "key": "http", "value": "80", "option": "TCP" }],
  "ReadinessProbe": {
    "exec": { "command": ["cat", "/tmp/healthy"] },
    "failureThreshold": "3"
  }
}]
""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("readinessProbe:");
        yaml.ShouldContain("exec:");
        yaml.ShouldContain("command:");
        yaml.ShouldContain("- \"cat\"");
        yaml.ShouldContain("failureThreshold: 3");
    }

    [Fact]
    public async Task GenerateAsync_StartupProbe_TcpSocket_GeneratesYaml()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[{
  "Name": "app", "Image": "nginx",
  "Ports": [{ "key": "http", "value": "80", "option": "TCP" }],
  "StartupProbe": {
    "tcpSocket": { "port": "8080" },
    "periodSeconds": "5"
  }
}]
""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("startupProbe:");
        yaml.ShouldContain("tcpSocket:");
        yaml.ShouldContain("port: 8080");
    }

    // === Security Context ===

    [Fact]
    public async Task GenerateAsync_SecurityContext_Capabilities_GeneratesYaml()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[{
  "Name": "app", "Image": "nginx",
  "Ports": [{ "key": "http", "value": "80", "option": "TCP" }],
  "SecurityContext": {
    "runAsNonRoot": "true",
    "readOnlyRootFilesystem": "true",
    "capabilities": {
      "drop": ["ALL"],
      "add": ["NET_BIND_SERVICE"]
    }
  }
}]
""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("securityContext:");
        yaml.ShouldContain("runAsNonRoot: true");
        yaml.ShouldContain("readOnlyRootFilesystem: true");
        yaml.ShouldContain("capabilities:");
        yaml.ShouldContain("drop:");
        yaml.ShouldContain("- \"ALL\"");
        yaml.ShouldContain("add:");
        yaml.ShouldContain("- \"NET_BIND_SERVICE\"");
    }

    // === Lifecycle ===

    [Fact]
    public async Task GenerateAsync_Lifecycle_PreStop_GeneratesYaml()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[{
  "Name": "app", "Image": "nginx",
  "Ports": [{ "key": "http", "value": "80", "option": "TCP" }],
  "Lifecycle": {
    "PreStop": {
      "exec": { "command": ["/bin/sh", "-c", "sleep 10"] }
    }
  }
}]
""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("lifecycle:");
        yaml.ShouldContain("preStop:");
        yaml.ShouldContain("exec:");
        yaml.ShouldContain("- \"/bin/sh\"");
    }

    // === Tolerations ===

    [Fact]
    public async Task GenerateAsync_Tolerations_GeneratesYaml()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.Tolerations",
            """[{"key": "dedicated", "operator": "Equal", "value": "web", "effect": "NoSchedule"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("tolerations:");
    }

    // === Annotations and Labels ===

    [Fact]
    public async Task GenerateAsync_DeploymentAnnotations_GeneratesYaml()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentAnnotations",
            """[{"Key": "prometheus.io/scrape", "Value": "true"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("annotations:");
        yaml.ShouldContain("\"prometheus.io/scrape\": \"true\"");
    }

    [Fact]
    public async Task GenerateAsync_DeploymentLabels_UsedAsSelector()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentLabels",
            """[{"Key": "tier", "Value": "frontend"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("labels:");
        yaml.ShouldContain("\"tier\": \"frontend\"");
        yaml.ShouldContain("matchLabels:");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task GenerateAsync_NewDeploymentWithoutSelector_KeepsLegacyDefault(string deploymentLabels)
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        if (deploymentLabels != null) AddProperty(action, KubernetesProperties.DeploymentLabels, deploymentLabels);

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var deployment = ReadYaml(result["deployment.yaml"]);
        var spec = (YamlMappingNode)deployment["spec"];

        spec["selector"]["matchLabels"]["app"].ToString().ShouldBe("minimal-deploy");
        spec["template"]["metadata"]["labels"].ShouldBe(spec["selector"]["matchLabels"]);
        ((YamlMappingNode)deployment["metadata"]).Children.ContainsKey("labels").ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, "metadata-only")]
    [InlineData("{}", "metadata-only")]
    [InlineData("""{"component":"configured"}""", "configured")]
    public async Task GenerateAsync_ExistingDeployment_PreservesOriginalSelectorAndPodLabels(string deploymentLabels, string expectedComponent)
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, KubernetesProperties.Namespace, "apps");
        if (deploymentLabels != null) AddProperty(action, KubernetesProperties.DeploymentLabels, deploymentLabels);
        AddProperty(action, KubernetesProperties.ServiceName, "minimal-service");
        AddProperty(action, KubernetesProperties.ServicePorts, """[{"name":"http","port":"80","targetPort":"80"}]""");

        const string originalYaml = """
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: minimal-deploy
              namespace: apps
              labels:
                component: metadata-only
            spec:
              selector:
                matchLabels:
                  octopusexport: OctopusExport
              template:
                metadata:
                  labels:
                    octopusexport: OctopusExport
                    monitoring: ""
                spec:
                  containers:
                    - name: web
                      image: nginx
            """;
        AddProperty(action, "Squid.Action.KubernetesContainers.CustomResourceYaml", originalYaml);

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var deployment = ReadYaml(result["deployment.yaml"]);
        var original = ReadYaml(result["customresource.yaml"]);

        Encoding.UTF8.GetString(result["customresource.yaml"]).ShouldBe(originalYaml);
        deployment["metadata"]["labels"]["component"].ToString().ShouldBe(expectedComponent);
        deployment["spec"]["selector"].ShouldBe(original["spec"]["selector"]);
        deployment["spec"]["template"]["metadata"]["labels"].ShouldBe(original["spec"]["template"]["metadata"]["labels"]);
        ReadYaml(result["service.yaml"])["spec"]["selector"].ShouldBe(original["spec"]["selector"]["matchLabels"]);
    }

    [Theory]
    [InlineData("""{"matchLabels":{"Octopus.Kubernetes.DeploymentName":"minimal-deploy"}}""", """{"Octopus.Kubernetes.DeploymentName":"minimal-deploy","track":"stable"}""", null)]
    [InlineData("""{"matchLabels":{"identity":""}}""", null, null)]
    [InlineData("{}", null, "matchLabels")]
    [InlineData("invalid", null, "DeploymentSelector")]
    [InlineData(null, "{}", "requires an explicit DeploymentSelector")]
    [InlineData("""{"matchLabels":{"app":"legacy"}}""", """{"app":"different"}""", "Pod template labels must include")]
    [InlineData("""{"matchExpressions":[{"key":"app","operator":"Exists"}]}""", null, "requires a Raw YAML step")]
    public async Task GenerateAsync_ExplicitSelector_IsPreservedOrReportsAnActionableError(string selector, string podLabels, string error)
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        if (selector != null) AddProperty(action, KubernetesProperties.DeploymentSelector, selector);
        if (podLabels != null) AddProperty(action, KubernetesProperties.PodTemplateLabels, podLabels);
        AddProperty(action, KubernetesProperties.DeploymentLabels, """{"component":"web"}""");

        if (error != null)
        {
            var ex = await Should.ThrowAsync<ResourceGenerationException>(() => _generator.GenerateAsync(step, action, CancellationToken.None));
            ex.Message.ShouldContain(error);
            ex.Message.ShouldContain("live spec.selector");
            return;
        }

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var deployment = ReadYaml(result["deployment.yaml"]);

        deployment["metadata"]["labels"].ShouldBe(ReadYaml(Encoding.UTF8.GetBytes("""{"component":"web"}""")));
        deployment["spec"]["selector"].ShouldBe(ReadYaml(Encoding.UTF8.GetBytes(selector)));
        deployment["spec"]["template"]["metadata"]["labels"].ShouldBe(podLabels == null
            ? deployment["spec"]["selector"]["matchLabels"]
            : ReadYaml(Encoding.UTF8.GetBytes(podLabels)));
    }

    [Theory]
    [InlineData("apps", "minimal-deploy", true)]
    [InlineData("other", "minimal-deploy", false)]
    [InlineData("apps", "extra", false)]
    public async Task GenerateAsync_CustomResource_OnlyUsesSelectorFromSameDeployment(string sourceNamespace, string sourceName, bool isMatch)
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, KubernetesProperties.Namespace, "apps");
        const string unrelated = "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: extra\n";
        var yaml = unrelated + $"""
            ---
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: {sourceName}
              namespace: {sourceNamespace}
            spec:
              selector:
                matchLabels:
                  legacy: original
              template:
                metadata:
                  labels:
                    legacy: original
            """;
        AddProperty(action, "Squid.Action.KubernetesContainers.CustomResourceYaml", yaml);

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var deployment = ReadYaml(result["deployment.yaml"]);

        Encoding.UTF8.GetString(result["customresource.yaml"]).ShouldBe(yaml);
        deployment["spec"]["selector"]["matchLabels"][isMatch ? "legacy" : "app"].ToString().ShouldBe(isMatch ? "original" : "minimal-deploy");
    }

    private static YamlNode ReadYaml(byte[] bytes)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(Encoding.UTF8.GetString(bytes)));
        return yaml.Documents[0].RootNode;
    }

    [Theory]
    [InlineData("minimal-deploy", "differs from spec.selector")]
    [InlineData(null, "spec.selector.matchLabels")]
    public async Task GenerateAsync_MatchingCustomDeploymentWithUnusableSelector_FailsBeforeApply(string sourceLabel, string error)
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        var selector = sourceLabel == null ? "{}" : $"{{matchLabels: {{app: {sourceLabel}}}}}";
        AddProperty(action, "Squid.Action.KubernetesContainers.CustomResourceYaml", $$"""
            apiVersion: apps/v1
            kind: Deployment
            metadata:
              name: minimal-deploy
            spec:
              selector: {{selector}}
              template:
                metadata:
                  labels:
                    app: minimal-deploy
            """);
        AddProperty(action, KubernetesProperties.DeploymentSelector, """{"matchLabels":{"app":"legacy"}}""");

        var ex = await Should.ThrowAsync<ResourceGenerationException>(() => _generator.GenerateAsync(step, action, CancellationToken.None));
        ex.Message.ShouldContain(error);
    }

    // === ConfigMap edge cases ===

    [Fact]
    public async Task GenerateAsync_ConfigMapMultilineValue_UsesBlockScalar()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "test-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["config.yaml"] = "key1: value1\nkey2: value2"
            }));

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);

        yaml.ShouldContain("\"config.yaml\": |");
    }

    [Fact]
    public async Task GenerateAsync_ConfigMapEmptyValue_RendersEmptyQuoted()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "test-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["EMPTY_VAR"] = ""
            }));

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);

        yaml.ShouldContain("\"EMPTY_VAR\": ''");
    }

    [Fact]
    public async Task GenerateAsync_ConfigMapValuesArrayFormat_GeneratesCorrectData()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "test-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            "[{\"Key\":\"APP_ENV\",\"Value\":\"production\"},{\"Key\":\"APP_PORT\",\"Value\":\"8080\"}]");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);

        yaml.ShouldContain("kind: ConfigMap");
        yaml.ShouldContain("name: \"test-config\"");
        yaml.ShouldContain("\"APP_ENV\": production");
        yaml.ShouldContain("\"APP_PORT\": '8080'");
    }

    // === Service ports integer values ===

    [Fact]
    public async Task GenerateAsync_ServicePortsIntegerValues_ParsesCorrectly()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "web-svc");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceType", "ClusterIP");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts",
            "[{\"name\":\"http\",\"port\":80,\"targetPort\":80,\"protocol\":\"TCP\"}]");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["service.yaml"]);

        yaml.ShouldContain("kind: Service");
        yaml.ShouldContain("port: 80");
        yaml.ShouldContain("targetPort: 80");
    }

    // === Service with NodePort ===

    [Fact]
    public async Task GenerateAsync_ServiceWithNodePort_ContainsNodePort()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "nodeport-svc");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceType", "NodePort");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts",
            """[{"name":"http","port":"80","targetPort":"80","nodePort":"30080","protocol":"TCP"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["service.yaml"]);

        yaml.ShouldContain("type: \"NodePort\"");
        yaml.ShouldContain("nodePort: 30080");
    }

    // === Service annotations ===

    [Fact]
    public async Task GenerateAsync_ServiceAnnotations_IncludedInMetadata()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "web-svc");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts",
            """[{"name":"http","port":"80","targetPort":"80","protocol":"TCP"}]""");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceAnnotations",
            """[{"Key":"service.beta.kubernetes.io/aws-load-balancer-type","Value":"nlb"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["service.yaml"]);

        yaml.ShouldContain("annotations:");
        yaml.ShouldContain("\"service.beta.kubernetes.io/aws-load-balancer-type\": \"nlb\"");
    }

    // === Service clusterIP ===

    [Fact]
    public async Task GenerateAsync_ServiceClusterIp_IncludedInSpec()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "web-svc");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts",
            """[{"name":"http","port":"80","targetPort":"80","protocol":"TCP"}]""");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceClusterIp", "10.96.0.100");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["service.yaml"]);

        yaml.ShouldContain("clusterIP: \"10.96.0.100\"");
    }

    // === Service named targetPort ===

    [Fact]
    public async Task GenerateAsync_ServiceNamedTargetPort_IncludedAsString()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "web-svc");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts",
            """[{"name":"http","port":"80","targetPort":"http","protocol":"TCP"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["service.yaml"]);

        yaml.ShouldContain("targetPort: \"http\"");
    }

    // === Malformed JSON resilience ===

    [Fact]
    public async Task GenerateAsync_MalformedContainersJson_ReturnsNoDeployment()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", "not valid json {{{");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotContainKey("deployment.yaml");
    }

    [Fact]
    public async Task GenerateAsync_MalformedServicePortsJson_ThrowsResourceGenerationException()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "test-svc");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts", "broken json");

        var ex = await Should.ThrowAsync<ResourceGenerationException>(
            () => _generator.GenerateAsync(step, action, CancellationToken.None));

        ex.Errors.ShouldContain(e => e.Contains("service.yaml"));
    }

    // === ImagePullSecrets ===

    [Fact]
    public async Task GenerateAsync_ImagePullSecrets_GeneratesYaml()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.PodSecurityImagePullSecrets",
            """[{"name": "my-registry-secret"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("imagePullSecrets:");
        yaml.ShouldContain("- name: \"my-registry-secret\"");
    }

    // === Deployment-ID versioned ConfigMap/Secret names ===

    [Fact]
    public async Task GenerateAsync_WithDeploymentId_ConfigMapHasVersionedName()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "my-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            JsonSerializer.Serialize(new Dictionary<string, string> { ["KEY"] = "val" }));
        AddProperty(action, "Squid.Internal.DeploymentIdSuffix", "deployments-42");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);

        yaml.ShouldContain("name: \"my-config-deployments-42\"");
    }

    [Fact]
    public async Task GenerateAsync_WithDeploymentId_SecretHasVersionedName()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.SecretName", "my-secret");
        AddProperty(action, "Squid.Action.KubernetesContainers.SecretValues",
            JsonSerializer.Serialize(new Dictionary<string, string> { ["PASSWORD"] = "s3cret" }));
        AddProperty(action, "Squid.Internal.DeploymentIdSuffix", "deployments-42");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["secret.yaml"]);

        yaml.ShouldContain("name: \"my-secret-deployments-42\"");
    }

    [Fact]
    public async Task GenerateAsync_WithoutDeploymentId_OriginalNames()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "my-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            JsonSerializer.Serialize(new Dictionary<string, string> { ["KEY"] = "val" }));

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);

        yaml.ShouldContain("name: \"my-config\"");
        yaml.ShouldNotContain("deployments-");
    }

    [Fact]
    public async Task GenerateAsync_WithoutConfigMapData_NoVersioning()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Internal.DeploymentIdSuffix", "deployments-42");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotContainKey("configmap.yaml");
    }

    // Identity rule shared with the Octopus import's dangling-reference diagnostic: only an exact ordinal
    // match is the step's own ConfigMap/Secret (and gets the deployment suffix); anything else is external.
    [Theory]
    [InlineData("app-config", "app-config", true)]
    [InlineData("App-Config", "app-config", false)]
    [InlineData(" app-config", "app-config", false)]
    [InlineData("app-config", "", false)]
    [InlineData("", "", false)]
    [InlineData(null, null, false)]
    [InlineData("app-config", null, false)]
    public void IsStepResourceReference_ExactOrdinalMatchOnly(string referenceName, string stepResourceName, bool expected)
    {
        KubernetesContainersActionYamlGenerator.IsStepResourceReference(referenceName, stepResourceName).ShouldBe(expected);
    }

    [Fact]
    public async Task GenerateAsync_WithDeploymentId_EnvFromConfigMapRefRewritten()
    {
        var (step, action) = CreateBackendScenario();
        AddProperty(action, "Squid.Internal.DeploymentIdSuffix", "deployments-42");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("\"squid-api-config-variables-deployments-42\"");
        yaml.ShouldNotContain("configMapRef:\n            name: \"squid-api-config-variables\"");
    }

    [Fact]
    public async Task GenerateAsync_WithDeploymentId_VolumeConfigMapRefRewritten()
    {
        var (step, action) = CreateFrontendScenario();
        AddProperty(action, "Squid.Internal.DeploymentIdSuffix", "deployments-42");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var yaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        yaml.ShouldContain("name: \"postboyweb-config-deployments-42\"");
    }

    [Fact]
    public async Task GenerateAsync_WithDeploymentId_ConfigMapYamlAndDeploymentEnvFromMatch()
    {
        var (step, action) = CreateBackendScenario();
        AddProperty(action, "Squid.Internal.DeploymentIdSuffix", "deployments-100");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);
        var configMapYaml = Encoding.UTF8.GetString(result["configmap.yaml"]);
        var deploymentYaml = Encoding.UTF8.GetString(result["deployment.yaml"]);

        configMapYaml.ShouldContain("name: \"squid-api-config-variables-deployments-100\"");
        deploymentYaml.ShouldContain("\"squid-api-config-variables-deployments-100\"");
    }

    // === Resource Type Routing ===

    [Theory]
    [InlineData("StatefulSet", "statefulset.yaml")]
    [InlineData("DaemonSet", "daemonset.yaml")]
    [InlineData("Job", "job.yaml")]
    public async Task GenerateAsync_ResourceType_RoutesToCorrectGenerator(string resourceType, string expectedFileName)
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentResourceType", resourceType);

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldContainKey(expectedFileName);
        result.ShouldNotContainKey("deployment.yaml");
    }

    [Theory]
    [InlineData("")]
    [InlineData("Deployment")]
    public async Task GenerateAsync_ResourceTypeDefaultOrDeployment_GeneratesDeploymentYaml(string resourceType)
    {
        var (step, action) = CreateMinimalDeploymentScenario();

        if (!string.IsNullOrEmpty(resourceType))
            AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentResourceType", resourceType);

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldContainKey("deployment.yaml");
        result.ShouldNotContainKey("statefulset.yaml");
        result.ShouldNotContainKey("daemonset.yaml");
        result.ShouldNotContainKey("job.yaml");
    }

    // === Resource generation failure detection ===

    [Fact]
    public async Task GenerateAsync_ConfigMapConfiguredButValuesMalformed_ThrowsResourceGenerationException()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "my-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues", "not valid json {{{");

        var ex = await Should.ThrowAsync<ResourceGenerationException>(
            () => _generator.GenerateAsync(step, action, CancellationToken.None));

        ex.Errors.ShouldContain(e => e.Contains("configmap.yaml"));
    }

    [Fact]
    public async Task GenerateAsync_SecretConfiguredButValuesMalformed_ThrowsResourceGenerationException()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.SecretName", "my-secret");
        AddProperty(action, "Squid.Action.KubernetesContainers.SecretValues", "not valid json {{{");

        var ex = await Should.ThrowAsync<ResourceGenerationException>(
            () => _generator.GenerateAsync(step, action, CancellationToken.None));

        ex.Errors.ShouldContain(e => e.Contains("secret.yaml"));
    }

    [Fact]
    public async Task GenerateAsync_ConfigMapNotConfigured_DoesNotThrow()
    {
        var (step, action) = CreateMinimalDeploymentScenario();

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotContainKey("configmap.yaml");
    }

    [Fact]
    public async Task GenerateAsync_ConfigMapConfiguredAndValid_GeneratesNormally()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "my-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            """[{"Key":"APP_ENV","Value":"production"}]""");

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldContainKey("configmap.yaml");
        var yaml = Encoding.UTF8.GetString(result["configmap.yaml"]);
        yaml.ShouldContain("kind: ConfigMap");
        yaml.ShouldContain("name: \"my-config\"");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void IsConfigured_ConfigMap_RequiresNameAndValues(bool hasValues, bool expected)
    {
        var generator = new ConfigMapResourceGenerator();
        var properties = new Dictionary<string, string>
        {
            ["Squid.Action.KubernetesContainers.ConfigMapName"] = "my-config"
        };

        if (hasValues)
            properties["Squid.Action.KubernetesContainers.ConfigMapValues"] = """[{"Key":"A","Value":"1"}]""";

        ((IKubernetesResourceGenerator)generator).IsConfigured(properties).ShouldBe(expected);
    }

    [Fact]
    public async Task GenerateAsync_IngressConfiguredButMalformed_ThrowsResourceGenerationException()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.IngressRules", "not valid json");

        var ex = await Should.ThrowAsync<ResourceGenerationException>(
            () => _generator.GenerateAsync(step, action, CancellationToken.None));

        ex.Errors.ShouldContain(e => e.Contains("ingress.yaml"));
    }

    [Fact]
    public async Task GenerateAsync_MultipleResourcesConfiguredButBroken_CollectsAllErrors()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "my-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues", "broken");
        AddProperty(action, "Squid.Action.KubernetesContainers.SecretName", "my-secret");
        AddProperty(action, "Squid.Action.KubernetesContainers.SecretValues", "broken");

        var ex = await Should.ThrowAsync<ResourceGenerationException>(
            () => _generator.GenerateAsync(step, action, CancellationToken.None));

        ex.Errors.Count.ShouldBe(2);
        ex.Errors.ShouldContain(e => e.Contains("configmap.yaml"));
        ex.Errors.ShouldContain(e => e.Contains("secret.yaml"));
    }

    // === Helpers ===

    // === Custom resource (Octopus "Custom resource" feature) ===

    [Fact]
    public async Task GenerateAsync_CustomResourceYaml_IsEmittedVerbatimAlongsideTheWorkload()
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        const string yaml = "apiVersion: example.com/v1\nkind: Widget\nmetadata:\n  name: w\n";
        AddProperty(action, "Squid.Action.KubernetesContainers.CustomResourceYaml", yaml);

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldContainKey("deployment.yaml");
        Encoding.UTF8.GetString(result[KubernetesContainersActionYamlGenerator.CustomResourceFileName]).ShouldBe(yaml);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GenerateAsync_NoCustomResourceYaml_EmitsNoCustomResourceFile(string yaml)
    {
        var (step, action) = CreateMinimalDeploymentScenario();
        if (yaml != null) AddProperty(action, "Squid.Action.KubernetesContainers.CustomResourceYaml", yaml);

        var result = await _generator.GenerateAsync(step, action, CancellationToken.None);

        result.ShouldNotContainKey(KubernetesContainersActionYamlGenerator.CustomResourceFileName);
    }

    [Fact]
    public void CustomResourceFileName_IsPinned()
    {
        KubernetesContainersActionYamlGenerator.CustomResourceFileName.ShouldBe("customresource.yaml");
    }

    private static (DeploymentStepDto step, DeploymentActionDto action) CreateFrontendScenario()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "Deploy frontend", StepType = "Deploy" };
        var action = new DeploymentActionDto
        {
            Id = 1,
            StepId = step.Id,
            Name = "Deploy postboyweb",
            ActionType = "Squid.KubernetesDeployContainers"
        };

        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentName", "postboyweb-deployment");
        AddProperty(action, "Squid.Action.KubernetesContainers.Namespace", "postboyweb-namespace");
        AddProperty(action, "Squid.Action.KubernetesContainers.Replicas", "1");
        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentStyle", "RollingUpdate");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "postboyweb-service");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceType", "ClusterIP");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts",
            """[{"name":"http","port":"8000","targetPort":"80","nodePort":"","protocol":"TCP"}]""");
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[
  {
    "Name": "postboyweb",
    "Image": "nginx:1.25",
    "Ports": [
      { "key": "http", "value": "80", "option": "TCP" }
    ],
    "Resources": {
      "requests": { "cpu": "100m", "memory": "256Mi" },
      "limits": { "cpu": "500m", "memory": "512Mi" }
    },
    "VolumeMounts": [
      { "key": "postboyweb-config-volume", "value": "/app/appsettings.json", "option": "appsettings.json" }
    ]
  }
]
""");
        AddProperty(action, "Squid.Action.KubernetesContainers.CombinedVolumes", """
[
  {
    "Name": "postboyweb-config-volume",
    "Type": "ConfigMap",
    "ReferenceName": "postboyweb-config"
  }
]
""");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "postboyweb-config");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["appsettings.json"] = "{ \"ApiBaseUrl\": \"https://api.example.com\" }"
            }));

        return (step, action);
    }

    private static (DeploymentStepDto step, DeploymentActionDto action) CreateBackendScenario()
    {
        var step = new DeploymentStepDto { Id = 2, Name = "Deploy backend", StepType = "Deploy" };
        var action = new DeploymentActionDto
        {
            Id = 2,
            StepId = step.Id,
            Name = "Deploy squid-api",
            ActionType = "Squid.KubernetesDeployContainers"
        };

        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentName", "squid-api-deployment");
        AddProperty(action, "Squid.Action.KubernetesContainers.Namespace", "squid-backend-namespace");
        AddProperty(action, "Squid.Action.KubernetesContainers.Replicas", "2");
        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentStyle", "RollingUpdate");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceName", "squid-api-service");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServiceType", "ClusterIP");
        AddProperty(action, "Squid.Action.KubernetesContainers.ServicePorts",
            """[{"name":"http","port":"8080","targetPort":"8080","nodePort":"","protocol":"TCP"}]""");
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[
  {
    "Name": "squid-api",
    "Image": "repo/squid-api:1.0",
    "Ports": [
      { "key": "http", "value": "8080", "option": "TCP" }
    ],
    "Resources": {
      "requests": { "cpu": "#{CpuRequests}", "memory": "#{MemoryRequests}" },
      "limits": { "cpu": "#{CpuLimits}", "memory": "#{MemoryLimits}" }
    },
    "ConfigMapEnvFromSource": [
      { "key": "squid-api-config-variables" }
    ]
  }
]
""");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapName", "squid-api-config-variables");
        AddProperty(action, "Squid.Action.KubernetesContainers.ConfigMapValues",
            JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["ConnectionStrings__DefaultConnection"] = "Host=example;Database=example;User Id=example;Password=example;",
                ["Serilog__MinimumLevel__Default"] = "Information"
            }));

        return (step, action);
    }

    private static (DeploymentStepDto step, DeploymentActionDto action) CreateMinimalDeploymentScenario()
    {
        var step = new DeploymentStepDto { Id = 1, Name = "test" };
        var action = new DeploymentActionDto { ActionType = "Squid.KubernetesDeployContainers" };

        AddProperty(action, "Squid.Action.KubernetesContainers.DeploymentName", "minimal-deploy");
        AddProperty(action, "Squid.Action.KubernetesContainers.Containers", """
[{ "Name": "app", "Image": "nginx:latest", "Ports": [{ "key": "http", "value": "80", "option": "TCP" }] }]
""");

        return (step, action);
    }

    private static void AddProperty(DeploymentActionDto action, string name, string value)
    {
        action.Properties.Add(new DeploymentActionPropertyDto
        {
            PropertyName = name,
            PropertyValue = value
        });
    }
}
