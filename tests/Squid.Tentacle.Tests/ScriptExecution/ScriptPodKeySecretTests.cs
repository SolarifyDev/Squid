using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Halibut;
using k8s.Models;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Contracts.Tentacle.V2;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Squid.Tentacle.ScriptExecution;
using Squid.Tentacle.Tests.Health;

namespace Squid.Tentacle.Tests.ScriptExecution;

/// <summary>
/// S-08 part 2: the sensitive-variable decryption password of a script pod lives in a short-lived per-job Kubernetes Secret, never in a file on the shared
/// RWX workspace. A stateful fake of the cluster API (Secrets and pods kept in memory) so lifecycle claims are proved, not just call counts: written
/// before the pod, referenced optionally, owned by the pod, and gone after Complete / Cancel / failed launch / orphan sweep.
/// </summary>
[Collection(TentacleMetricsCollection.Name)]
public sealed class ScriptPodKeySecretTests : IDisposable
{
    private const string Password = "per-job-password-9f3a";
    private const string SecretValue = "S08-hidden-value-77";
    private const string Namespace = "test-ns";

    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"squid-s08-{Guid.NewGuid():N}");
    private readonly KubernetesSettings _k8s = new() { TentacleNamespace = Namespace, ScriptPodImage = "img@sha256:abc123def456789012345678901234567890123456789012345678901234aa77", ScriptPodServiceAccount = "sa", PvcClaimName = "pvc" };
    private readonly Cluster _cluster = new();

    public ScriptPodKeySecretTests()
    {
        DiskSpaceChecker.Enabled = false;
        Directory.CreateDirectory(_workspace);
    }

    // ── launch: where the password goes ──

    [Fact]
    public void Launch_WritesNoKeyFileAnywhereOnTheSharedWorkspace()
    {
        var ticket = Start(Service()).Ticket.TaskId;

        File.Exists(Path.Combine(_workspace, ticket, "sensitiveVariables.json")).ShouldBeTrue("the ciphertext still ships to the workspace");
        Directory.GetFiles(_workspace, "*", SearchOption.AllDirectories).Where(f => f.EndsWith(".key", StringComparison.Ordinal)).ShouldBeEmpty();
        Directory.GetFiles(_workspace, "*", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains(Password, StringComparison.Ordinal)).ShouldBeEmpty("the password must not be in any workspace file");
    }

    [Fact]
    public void Launch_CreatesAPerJobSecretHoldingThePassword()
    {
        var ticket = Start(Service()).Ticket.TaskId;
        var secret = _cluster.Secrets[ScriptKeySecrets.NameFor(ticket)];

        secret.StringData[ScriptKeySecrets.PasswordKey].ShouldBe(Password);
        secret.Metadata.Labels[ScriptKeySecrets.ContextTypeLabel].ShouldBe(ScriptKeySecrets.ContextTypeValue);
        secret.Metadata.Annotations[ScriptKeySecrets.TicketAnnotation].ShouldBe(ticket);
        _cluster.SecretNamespaces.ShouldAllBe(ns => ns == Namespace);
    }

    [Fact]
    public void Launch_Pod_ReferencesTheSecretOptionally_AndNeverCarriesThePassword()
    {
        var ticket = Start(Service()).Ticket.TaskId;
        var pod = _cluster.Pods.Values.Single();
        var env = pod.Spec.Containers.Single(c => c.Name == "script").Env.Single(e => e.Name == "SQUID_CALAMARI_SENSITIVE_PASSWORD");

        env.Value.ShouldBeNull();
        env.ValueFrom.SecretKeyRef.Name.ShouldBe(ScriptKeySecrets.NameFor(ticket));
        env.ValueFrom.SecretKeyRef.Key.ShouldBe(ScriptKeySecrets.PasswordKey);
        env.ValueFrom.SecretKeyRef.Optional.ShouldBe(true, "a missing Secret must never stop the pod from starting");
        k8s.KubernetesJson.Serialize(pod).ShouldNotContain(Password);
    }

    [Fact]
    public void Launch_SecretBecomesOwnedByThePod_SoKubernetesDeletesItWithThePod()
    {
        var ticket = Start(Service()).Ticket.TaskId;
        var pod = _cluster.Pods.Values.Single();
        var owner = _cluster.Secrets[ScriptKeySecrets.NameFor(ticket)].Metadata.OwnerReferences.Single();

        owner.Kind.ShouldBe("Pod");
        owner.Name.ShouldBe(pod.Metadata.Name);
        owner.Uid.ShouldBe(pod.Metadata.Uid);
    }

    [Fact]
    public void Launch_StillMasksTheSensitiveValues_WithoutTheKeyFile()
    {
        var service = Service();
        var ticket = Start(service).Ticket.TaskId;

        service.ActiveScripts[ticket].SensitiveValues.ShouldContain(SecretValue);
    }

    [Fact]
    public void Launch_WithoutSensitiveVariables_CreatesNoSecretAndAddsNoEnvVar()
    {
        var service = Service();

        service.StartScript(Command(NewTicket(), null));

        _cluster.Secrets.ShouldBeEmpty();
        _cluster.Pods.Values.Single().Spec.Containers.Single(c => c.Name == "script").Env.Select(e => e.Name).ShouldBe(new[] { "SQUID_RUNNING_IN_CONTAINER", "SQUID_TICKET_ID", "SQUID_NAMESPACE", "SQUID_WORKSPACE" });
    }

    [Fact]
    public void SecretWriteFails_ScriptStillStarts_NoKeyFileIsWrittenAsAFallback()
    {
        _cluster.FailSecretWrites = true;
        var service = Service();

        var ticket = Start(service).Ticket.TaskId;

        service.ActiveScripts.ContainsKey(ticket).ShouldBeTrue("a Secret that cannot be written must not fail a script that ran before");
        _cluster.Pods.Values.Single().Spec.Containers.Single(c => c.Name == "script").Env.ShouldNotContain(e => e.Name == "SQUID_CALAMARI_SENSITIVE_PASSWORD");
        Directory.GetFiles(_workspace, "*.key", SearchOption.AllDirectories).ShouldBeEmpty();
        service.ActiveScripts[ticket].SensitiveValues.ShouldContain(SecretValue);
    }

    // ── cleanup: nothing leaks ──

    [Fact]
    public void PodCreationFails_KeySecretIsDeleted_AndNothingIsLeftOnTheWorkspace()
    {
        _cluster.FailPodCreate = true;
        var ticket = NewTicket();

        var status = Service().StartScript(Command(ticket, Password));

        status.ExitCode.ShouldNotBe(0);
        _cluster.Secrets.ShouldBeEmpty();
        Directory.Exists(Path.Combine(_workspace, ticket)).ShouldBeFalse();
    }

    [Theory]
    [InlineData("Succeeded", 0)]
    [InlineData("Failed", 1)]
    [InlineData("Failed", 137)]
    public void Complete_DeletesTheKeySecret_ForSuccessFailureAndTimeout(string phase, int exitCode)
    {
        var service = Service();
        var ticket = Start(service).Ticket.TaskId;

        _cluster.Phase = phase;
        _cluster.ExitCode = exitCode;
        service.CompleteScript(new CompleteScriptCommand(new ScriptTicket(ticket), 0));

        _cluster.Secrets.ShouldBeEmpty();
        _cluster.Pods.ShouldBeEmpty();
        Directory.Exists(Path.Combine(_workspace, ticket)).ShouldBeFalse();
    }

    [Fact]
    public void Cancel_DeletesTheKeySecret()
    {
        var service = Service();
        var ticket = Start(service).Ticket;

        service.CancelScript(new CancelScriptCommand(ticket, 0));

        _cluster.Secrets.ShouldBeEmpty();
        _cluster.Pods.ShouldBeEmpty();
    }

    [Fact]
    public void CompleteOverV2_DeletesTheKeySecret()
    {
        var service = Service();
        var ticket = Start(service).Ticket;

        _cluster.Phase = "Succeeded";
        service.CompleteScript(new CompleteScriptCommandV2(ticket, 0));

        _cluster.Secrets.ShouldBeEmpty();
    }

    [Fact]
    public void SweepOrphans_DeletesKeySecretsWithoutAPod_AndKeepsTheOnesOfLivePods()
    {
        var service = Service();
        var live = Start(service).Ticket.TaskId;
        var keys = new ScriptKeySecrets(_cluster.Ops.Object, Namespace);

        keys.TryUpsert("orphan-ticket-1", "pw");
        keys.TryUpsert("orphan-ticket-2", "pw");

        service.SweepOrphanedKeySecrets().ShouldBe(2);

        _cluster.Secrets.Keys.ShouldBe(new[] { ScriptKeySecrets.NameFor(live) });
    }

    // ── recovery after an agent restart / upgrade ──

    [Fact]
    public void Recovery_ReadsThePasswordFromTheSecret_WithNoKeyFile()
    {
        var launcher = Service();
        var ticket = Start(launcher).Ticket.TaskId;
        var restarted = Service();

        restarted.RecoverSensitiveValues(Path.Combine(_workspace, ticket), ticket, _cluster.Pods.Keys.Single()).ShouldContain(SecretValue);
    }

    [Fact]
    public void Recovery_ScriptLaunchedByAnOlderAgent_StillMasksFromItsKeyFile_AndMovesTheKeyIntoASecret()
    {
        var ticket = NewTicket();
        var workDir = LegacyWorkspace(ticket);
        _cluster.AddPod("squid-script-legacy", ticket);

        var values = Service().RecoverSensitiveValues(workDir, ticket, "squid-script-legacy");

        values.ShouldContain(SecretValue);
        File.Exists(Path.Combine(workDir, "sensitiveVariables.json.key")).ShouldBeFalse("the key must leave the shared volume");
        _cluster.Secrets[ScriptKeySecrets.NameFor(ticket)].StringData[ScriptKeySecrets.PasswordKey].ShouldBe(Password);
        _cluster.Secrets[ScriptKeySecrets.NameFor(ticket)].Metadata.OwnerReferences.Single().Name.ShouldBe("squid-script-legacy");
    }

    [Fact]
    public void Recovery_LegacyKeyFile_IsKept_WhenTheSecretCannotBeWritten()
    {
        _cluster.FailSecretWrites = true;
        var ticket = NewTicket();
        var workDir = LegacyWorkspace(ticket);
        _cluster.AddPod("squid-script-legacy", ticket);

        Service().RecoverSensitiveValues(workDir, ticket, "squid-script-legacy").ShouldContain(SecretValue);

        File.Exists(Path.Combine(workDir, "sensitiveVariables.json.key")).ShouldBeTrue("never lose the only copy of the key");
    }

    [Fact]
    public void RecoveryService_RecoveredScript_MasksFromTheSecret_ThroughTheRealRestoreSeam()
    {
        var launcher = Service();
        var ticket = Start(launcher).Ticket.TaskId;
        var podName = _cluster.Pods.Keys.Single();
        var restarted = Service();

        ScriptStateFile.Write(Path.Combine(_workspace, ticket), new ScriptStateFile { TicketId = ticket, PodName = podName, EosMarkerToken = "eos", Isolation = "NoIsolation", CreatedAt = DateTimeOffset.UtcNow });
        new ScriptRecoveryService().RecoverScripts(_workspace, restarted, new KubernetesPodManager(_cluster.Ops.Object, _k8s), restarted.IsolationMutex);

        restarted.ActiveScripts[ticket].SensitiveValues.ShouldContain(SecretValue);
    }

    // ── ticket whitelist ──

    [Theory]
    [InlineData("../outside")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("has space")]
    [InlineData("trailing-newline\n")]
    [InlineData("")]
    [InlineData("nul\0byte")]
    public void Start_InvalidTicket_Throws_AndCreatesNothing(string ticket)
    {
        Should.Throw<ArgumentException>(() => Service().StartScript(Command(ticket, Password)));

        _cluster.Pods.ShouldBeEmpty();
        _cluster.Secrets.ShouldBeEmpty();
        Directory.GetFileSystemEntries(_workspace).ShouldBeEmpty();
    }

    [Fact]
    public void Start_TicketLongerThan64_Throws()
    {
        Should.Throw<ArgumentException>(() => Service().StartScript(Command(new string('a', 65), Password)));
    }

    [Theory]
    [InlineData("0123456789abcdef0123456789abcdef")]
    [InlineData("upgrade-12-0123456789abcdef0123456789abcdef")]
    [InlineData("With_Underscore-and-Hyphen1")]
    public void Start_TheTicketShapesTheServerSends_AreAccepted(string ticket)
    {
        var status = Service().StartScript(Command(ticket, null));

        status.State.ShouldBe(ProcessState.Running);
    }

    [Fact]
    public void CompleteAndCancel_WithATraversalTicket_NeverTouchAnythingOutsideTheWorkspace()
    {
        var outside = Path.Combine(Path.GetTempPath(), $"squid-s08-outside-{Guid.NewGuid():N}");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "scriptstate.json"), "{}");

        try
        {
            var relative = "../" + Path.GetFileName(outside);
            var service = Service();

            Should.Throw<ArgumentException>(() => service.CompleteScript(new CompleteScriptCommand(new ScriptTicket(relative), 0)));
            Should.Throw<ArgumentException>(() => service.CancelScript(new CancelScriptCommand(new ScriptTicket(relative), 0)));
            service.GetStatus(new ScriptStatusRequest(new ScriptTicket(relative), 0));

            File.Exists(Path.Combine(outside, "scriptstate.json")).ShouldBeTrue();
        }
        finally
        {
            Directory.Delete(outside, true);
        }
    }

    [Fact]
    public void TicketIdValidator_IsTheSharedDefinition_PinnedPatternAndAnchoredAtTheEnd()
    {
        TicketIdValidator.PatternText.ShouldBe("^[a-zA-Z0-9_-]{1,64}$");
        TicketIdValidator.IsValid("ok-1_A").ShouldBeTrue();
        TicketIdValidator.IsValid("ok\n").ShouldBeFalse("$ would accept a trailing newline; the shared check must not");
        TicketIdValidator.IsValid(null).ShouldBeFalse();
    }

    [Fact]
    public void LocalScriptService_UsesTheSameSharedValidator()
    {
        Should.Throw<ArgumentException>(() => LocalScriptService.ResolveWorkDir("ok\n"));
        Should.Throw<ArgumentException>(() => LocalScriptService.ResolveWorkDir("../x"));
        LocalScriptService.ResolveWorkDir("ok-1").ShouldEndWith("squid-tentacle-ok-1");
    }

    // ── helpers ──

    private ScriptPodService Service() => new(new TentacleSettings { WorkspacePath = _workspace }, _k8s, new KubernetesPodManager(_cluster.Ops.Object, _k8s), _cluster.Ops.Object);

    private ScriptStatusResponse Start(ScriptPodService service) => service.StartScript(Command(NewTicket(), Password));

    private static string NewTicket() => Guid.NewGuid().ToString("N");

    private static StartScriptCommand Command(string ticket, string? password)
    {
        var files = password == null ? Array.Empty<ScriptFile>() : new[] { new ScriptFile("sensitiveVariables.json", DataStream.FromBytes(Envelope(Password, SecretValue)), password) };

        return new StartScriptCommand(new ScriptTicket(ticket), "echo hi", ScriptIsolationLevel.NoIsolation, TimeSpan.FromMinutes(5), null, Array.Empty<string>(), null, TimeSpan.Zero, files);
    }

    private string LegacyWorkspace(string ticket)
    {
        var workDir = Path.Combine(_workspace, ticket);
        Directory.CreateDirectory(workDir);
        File.WriteAllBytes(Path.Combine(workDir, "sensitiveVariables.json"), Envelope(Password, SecretValue));
        File.WriteAllText(Path.Combine(workDir, "sensitiveVariables.json.key"), Password);

        return workDir;
    }

    private static byte[] Envelope(string password, string value)
    {
        var plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Dictionary<string, string> { ["token"] = value }));
        var salt = System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        using var kdf = new System.Security.Cryptography.Rfc2898DeriveBytes(password, salt, 600_000, System.Security.Cryptography.HashAlgorithmName.SHA256);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];

        using (var aes = new System.Security.Cryptography.AesGcm(kdf.GetBytes(32), 16))
            aes.Encrypt(nonce, plain, cipher, tag);

        return "V2__"u8.ToArray().Concat(salt).Concat(nonce).Concat(cipher).Concat(tag).ToArray();
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspace, true); } catch { }
    }

    /// <summary>The cluster API as a small state machine: pods and Secrets are really created, listed by label and deleted.</summary>
    private sealed class Cluster
    {
        public Dictionary<string, V1Secret> Secrets { get; } = new();
        public Dictionary<string, V1Pod> Pods { get; } = new();
        public List<string> SecretNamespaces { get; } = new();
        public bool FailSecretWrites { get; set; }
        public bool FailPodCreate { get; set; }
        public string Phase { get; set; } = "Running";
        public int ExitCode { get; set; }
        public Mock<IKubernetesPodOperations> Ops { get; } = new();

        public Cluster()
        {
            Ops.Setup(o => o.CreatePod(It.IsAny<V1Pod>(), It.IsAny<string>())).Returns((V1Pod pod, string ns) =>
            {
                if (FailPodCreate) throw new InvalidOperationException("pod create refused");

                pod.Metadata.Uid = $"uid-{pod.Metadata.Name}";
                pod.Metadata.ResourceVersion = "1";
                Pods[pod.Metadata.Name] = pod;

                return pod;
            });
            Ops.Setup(o => o.ListPods(It.IsAny<string>(), It.IsAny<string>())).Returns((string ns, string selector) => new V1PodList { Items = Pods.Values.Where(p => Matches(p.Metadata.Labels, selector)).ToList() });
            Ops.Setup(o => o.ReadPodStatus(It.IsAny<string>(), It.IsAny<string>())).Returns((string name, string ns) => ReadPod(name));
            Ops.Setup(o => o.DeletePod(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>())).Callback((string name, string ns, int? grace) => Pods.Remove(name));
            Ops.Setup(o => o.DeletePod(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<string>())).Callback((string name, string ns, int? grace, string uid) =>
            {
                if (!Pods.TryGetValue(name, out var deletedPod) || deletedPod.Metadata.Uid != uid) return;

                var hasFinalizer = deletedPod.Metadata.Finalizers?.Contains(KubernetesPodManager.ScriptStopEvidenceFinalizer) == true;
                if (!hasFinalizer || Phase is "Succeeded" or "Failed")
                {
                    Pods.Remove(name);
                    var ownedSecrets = Secrets
                        .Where(pair => pair.Value.Metadata.OwnerReferences?.Any(owner => owner.Uid == uid) == true)
                        .Select(pair => pair.Key)
                        .ToArray();
                    foreach (var secretName in ownedSecrets) Secrets.Remove(secretName);
                }
                else
                {
                    Phase = "Failed";
                }
            });
            Ops.Setup(o => o.CreateOrReplaceSecret(It.IsAny<V1Secret>(), It.IsAny<string>())).Returns((V1Secret secret, string ns) =>
            {
                if (FailSecretWrites && secret.Metadata.Labels.ContainsKey(ScriptKeySecrets.ContextTypeLabel)) throw new InvalidOperationException("secret write refused");

                SecretNamespaces.Add(ns);
                Secrets[secret.Metadata.Name] = secret;

                return secret;
            });
            Ops.Setup(o => o.DeleteSecret(It.IsAny<string>(), It.IsAny<string>())).Callback((string name, string ns) => Secrets.Remove(name));
            Ops.Setup(o => o.ListSecrets(It.IsAny<string>(), It.IsAny<string>())).Returns((string ns, string selector) => new V1SecretList { Items = Secrets.Values.Where(s => Matches(s.Metadata.Labels, selector)).ToList() });
            Ops.Setup(o => o.ReadPodLog(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>())).Returns(() => new MemoryStream());
            Ops.Setup(o => o.ReadPodLogFollow(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTime?>())).Returns(() => new MemoryStream());
        }

        public void AddPod(string name, string ticket)
        {
            Pods[name] = new V1Pod { Metadata = new V1ObjectMeta { Name = name, Uid = $"uid-{name}", ResourceVersion = "1", Labels = new Dictionary<string, string> { ["squid.io/ticket-id"] = ticket } } };
        }

        private V1Pod ReadPod(string name)
        {
            if (!Pods.TryGetValue(name, out var pod))
                throw new k8s.Autorest.HttpOperationException { Response = new k8s.Autorest.HttpResponseMessageWrapper(new System.Net.Http.HttpResponseMessage(System.Net.HttpStatusCode.NotFound), string.Empty) };

            var terminal = Phase is "Succeeded" or "Failed";
            var script = new V1ContainerStatus { Name = "script", State = terminal ? new V1ContainerState { Terminated = new V1ContainerStateTerminated { ExitCode = ExitCode } } : null };

            return new V1Pod { Metadata = pod.Metadata, Status = new V1PodStatus { Phase = Phase, ContainerStatuses = new[] { script } } };
        }

        private static bool Matches(IDictionary<string, string>? labels, string selector)
            => selector.Split(',').All(term => term.Split('=') is [var key, var value] && labels != null && labels.TryGetValue(key, out var actual) && actual == value);
    }
}
