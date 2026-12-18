using System.Text;
using System.Text.Json;
using Halibut;
using k8s;
using k8s.Models;
using Shouldly;
using Squid.Core.Services.Common;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Hardening;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Xunit;

namespace Squid.E2ETests.Deployments.Kubernetes.Agent;

/// <summary>
/// S-08 part 2 on a REAL cluster (workflow <c>K8s Pipeline E2E</c>, <c>.github/workflows/e2e-k8s-pipeline.yml</c>, Kind): the real
/// <see cref="ScriptPodService"/> drives the real API server. Fidelity: high for the Secret / pod-spec / ownerReference / garbage-collection
/// claims (the cluster is the oracle); the script container itself cannot run <c>bash</c> from the preloaded busybox image, so the password
/// reaching a container's environment is proved with a probe pod built from the same <c>BuildKeyEnvVars</c> object the script pod uses.
/// Asserts the real side effects: the Secret holds the password, the pod only references it, no <c>.key</c> (and no file holding the password)
/// exists on the workspace, and the Secret is gone after Cancel, after an external pod deletion is confirmed stopped, and when orphaned.
/// </summary>
[Collection("KindCluster")]
[Trait("Category", "E2E")]
public sealed class KubernetesScriptPodKeySecretE2ETests : IAsyncLifetime
{
    private const string Password = "e2e-per-job-password-31c7";
    private const string SecretValue = "E2E-hidden-value-4471";

    private readonly KindClusterFixture _cluster;
    private readonly string _ns = $"squid-key-e2e-{Guid.NewGuid():N}"[..28];
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"squid-key-e2e-{Guid.NewGuid():N}");
    private KubernetesPodOperations _ops = null!;
    private KubernetesSettings _settings = null!;

    public KubernetesScriptPodKeySecretE2ETests(KindClusterFixture cluster)
    {
        _cluster = cluster;
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_workspace);

        _ops = new KubernetesPodOperations(new k8s.Kubernetes(KubernetesClientConfiguration.BuildConfigFromConfigFile(_cluster.Kubeconfig)));
        _settings = new KubernetesSettings
        {
            TentacleNamespace = _ns, ScriptPodImage = "busybox:latest", ScriptPodServiceAccount = "default", PvcClaimName = "ws",
            ScriptPodRunAsUser = 1000, ScriptPodGracePeriodSeconds = 5
        };

        await _cluster.KubectlAsync($"create namespace {_ns}");
        await ApplyAsync($"apiVersion: v1\nkind: PersistentVolumeClaim\nmetadata: {{name: ws, namespace: {_ns}}}\nspec: {{accessModes: [ReadWriteOnce], resources: {{requests: {{storage: 10Mi}}}}}}\n");
    }

    public async Task DisposeAsync()
    {
        try { await _cluster.KubectlAsync($"delete namespace {_ns} --wait=false"); } catch { }
        try { Directory.Delete(_workspace, true); } catch { }
    }

    [Fact]
    public async Task Launch_PutsThePasswordInAPerJobSecret_NotOnTheWorkspace_AndCancelRemovesIt()
    {
        var service = NewService();
        var ticket = NewTicket();

        service.StartScript(Command(ticket));

        var secretName = ScriptKeySecrets.NameFor(ticket);
        var secret = await GetJsonAsync($"get secret {secretName} -n {_ns} -o json");
        Encoding.UTF8.GetString(Convert.FromBase64String(secret.GetProperty("data").GetProperty("password").GetString()!)).ShouldBe(Password, "the real Secret must hold the password");

        var podJson = await _cluster.KubectlAsync($"get pods -n {_ns} -l squid.io/ticket-id={ticket} -o json");
        podJson.ShouldNotContain(Password, Case.Sensitive, "the pod spec must only reference the Secret");
        var pod = JsonDocument.Parse(podJson).RootElement.GetProperty("items")[0];
        var env = pod.GetProperty("spec").GetProperty("containers")[0].GetProperty("env").EnumerateArray().Single(e => e.GetProperty("name").GetString() == "SQUID_CALAMARI_SENSITIVE_PASSWORD");
        env.TryGetProperty("value", out _).ShouldBeFalse();
        env.GetProperty("valueFrom").GetProperty("secretKeyRef").GetProperty("name").GetString().ShouldBe(secretName);

        var owner = secret.GetProperty("metadata").GetProperty("ownerReferences")[0];
        owner.GetProperty("kind").GetString().ShouldBe("Pod");
        owner.GetProperty("uid").GetString().ShouldBe(pod.GetProperty("metadata").GetProperty("uid").GetString(), "the Secret must be owned by its pod");

        AssertNoKeyOnWorkspace();

        service.CancelScript(new CancelScriptCommand(new ScriptTicket(ticket), 0));

        await WaitUntilAsync(async () => !await ExistsAsync($"secret {secretName}"), "the key Secret must be deleted when the script is cancelled");
        await WaitUntilAsync(async () => !await ExistsAsync($"pod squid-script-{ticket[..12]}"), "the script pod must be deleted when the script is cancelled");
    }

    [Fact]
    public async Task APodThatReferencesTheSecretByTheRealEnvObject_ReadsThePasswordInsideTheContainer()
    {
        var ticket = NewTicket();
        new ScriptKeySecrets(_ops, _ns).TryUpsert(ticket, Password).ShouldNotBeNull();

        _ops.CreatePod(new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "key-probe", NamespaceProperty = _ns },
            Spec = new V1PodSpec
            {
                RestartPolicy = "Never",
                Containers = new List<V1Container> { new() { Name = "probe", Image = "busybox:latest", ImagePullPolicy = "IfNotPresent", Command = new[] { "sh", "-c", "printenv SQUID_CALAMARI_SENSITIVE_PASSWORD" }, Env = KubernetesPodManager.BuildKeyEnvVars(ScriptKeySecrets.NameFor(ticket)) } }
            }
        }, _ns);

        await WaitUntilAsync(async () => (await _cluster.KubectlAsync($"get pod key-probe -n {_ns} -o jsonpath={{.status.phase}}")).Trim() is "Succeeded" or "Failed", "the probe pod must finish", 120);

        (await _cluster.KubectlAsync($"logs key-probe -n {_ns}")).Trim().ShouldBe(Password, "the container must receive the password from the Secret through the env object the script pod uses");
    }

    [Fact]
    public async Task DeletingThePodBehindTheAgentsBack_LetsKubernetesGarbageCollectTheSecret()
    {
        var service = NewService();
        var ticket = NewTicket();
        service.StartScript(Command(ticket));
        var secretName = ScriptKeySecrets.NameFor(ticket);
        (await ExistsAsync($"secret {secretName}")).ShouldBeTrue();

        await _cluster.KubectlAsync($"delete pod squid-script-{ticket[..12]} -n {_ns} --wait=true --grace-period=0 --force");

        await WaitUntilAsync(async () => !await ExistsAsync($"secret {secretName}"), "the ownerReference must make Kubernetes delete the Secret with its pod", 120);
    }

    [Fact]
    public async Task ExternalPodDeletion_RemainsFinalizedUntilStopIsConfirmed_ThenGarbageCollectsTheSecret()
    {
        var service = NewService();
        var ticket = NewTicket();
        var podName = $"squid-script-{ticket[..12]}";
        service.StartScript(Command(ticket, requireProcessTreeStop: true));
        var secretName = ScriptKeySecrets.NameFor(ticket);
        (await ExistsAsync($"secret {secretName}")).ShouldBeTrue();

        // Simulate a graceful deletion outside the agent. The stop-evidence
        // finalizer must keep the Pod (and its owned Secret) until the agent
        // confirms the kubelet stopped the container. Do not force-delete: that
        // intentionally provides no process-stop evidence.
        await _cluster.KubectlAsync($"delete pod {podName} -n {_ns} --wait=false --grace-period=5");

        var deletingPod = _ops.ReadPodStatus(podName, _ns);
        deletingPod.Metadata.DeletionTimestamp.ShouldNotBeNull();
        deletingPod.Metadata.Finalizers.ShouldContain(KubernetesPodManager.ScriptStopEvidenceFinalizer);
        (await ExistsAsync($"secret {secretName}")).ShouldBeTrue("the Secret must remain while the Pod stop is unconfirmed");

        await WaitUntilAsync(() =>
        {
            var stop = service.CancelScript(new CancelScriptCommand(new ScriptTicket(ticket), 0));

            return Task.FromResult(stop.StopConfirmed);
        }, "the agent must confirm the Pod stop before releasing its finalizer", 120);

        await WaitUntilAsync(async () => !await ExistsAsync($"secret {secretName}"), "the ownerReference must make Kubernetes delete the Secret with its pod", 120);
        await WaitUntilAsync(async () => !await ExistsAsync($"pod {podName}"), "the Pod should be deleted after the stop-evidence finalizer is released", 120);
    }

    [Fact]
    public async Task StartupSweep_DeletesOrphanedKeySecrets_AndKeepsTheOnesOfLivePods()
    {
        var service = NewService();
        var live = NewTicket();
        service.StartScript(Command(live));
        var orphan = NewTicket();
        new ScriptKeySecrets(_ops, _ns).TryUpsert(orphan, Password).ShouldNotBeNull();

        service.SweepOrphanedKeySecrets().ShouldBe(1);

        (await ExistsAsync($"secret {ScriptKeySecrets.NameFor(orphan)}")).ShouldBeFalse();
        (await ExistsAsync($"secret {ScriptKeySecrets.NameFor(live)}")).ShouldBeTrue("a live pod's key must survive the sweep");
    }

    private ScriptPodService NewService() => new(new TentacleSettings { WorkspacePath = _workspace }, _settings, new KubernetesPodManager(_ops, _settings), _ops);

    private static string NewTicket() => Guid.NewGuid().ToString("N");

    private static StartScriptCommand Command(string ticket, bool requireProcessTreeStop = false)
    {
        var envelope = new SquidVariableEncryption(Password).Encrypt(JsonSerializer.Serialize(new Dictionary<string, string> { ["token"] = SecretValue }), SensitiveVariableFormat.V2);

        return new StartScriptCommand(new ScriptTicket(ticket), "echo hi", ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(5), null, Array.Empty<string>(), null, TimeSpan.Zero, new ScriptFile("sensitiveVariables.json", DataStream.FromBytes(envelope), Password))
        {
            RequireProcessTreeStop = requireProcessTreeStop
        };
    }

    private void AssertNoKeyOnWorkspace()
    {
        var files = Directory.GetFiles(_workspace, "*", SearchOption.AllDirectories);

        files.Where(f => f.EndsWith(".key", StringComparison.Ordinal)).ShouldBeEmpty("no .key file may exist on the shared workspace");
        files.Where(f => File.ReadAllText(f).Contains(Password, StringComparison.Ordinal)).ShouldBeEmpty("no workspace file may hold the password");
    }

    private async Task<JsonElement> GetJsonAsync(string args) => JsonDocument.Parse(await _cluster.KubectlAsync(args)).RootElement;

    private async Task<bool> ExistsAsync(string resource)
    {
        try
        {
            await _cluster.KubectlAsync($"get {resource} -n {_ns}");

            return true;
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("NotFound", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
    }

    private async Task ApplyAsync(string yaml)
    {
        var path = Path.Combine(_workspace, $"apply-{Guid.NewGuid():N}.yaml");
        await File.WriteAllTextAsync(path, yaml);

        await _cluster.KubectlAsync($"apply -f {path}");
        File.Delete(path);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string failure, int seconds = 60)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);

        while (DateTime.UtcNow < deadline)
        {
            if (await condition()) return;

            await Task.Delay(1000);
        }

        throw new Xunit.Sdk.XunitException($"Timed out after {seconds}s: {failure}. Diagnose with `kubectl get pods,secrets -A`.");
    }
}
