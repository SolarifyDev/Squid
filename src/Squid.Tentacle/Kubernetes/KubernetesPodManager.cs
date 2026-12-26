using System.Collections.Concurrent;
using k8s.Models;
using Squid.Message.Constants;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.ScriptExecution.V2;
using Serilog;

namespace Squid.Tentacle.Kubernetes;

public partial class KubernetesPodManager
{
    public const string PhaseNotFound = "NotFound";
    public const string ScriptStopEvidenceFinalizer = "squid.io/script-stop-evidence";
    internal static readonly TimeSpan DefaultMissingPodGracePeriod = TimeSpan.FromSeconds(30);

    private sealed class RefCountedLock
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);
        public int RefCount;
    }

    private readonly IKubernetesPodOperations _ops;
    private readonly KubernetesSettings _settings;
    private readonly ScriptPodTemplateProvider _templateProvider;
    private readonly ImagePullSecretManager _pullSecretManager;
    private readonly PodStateCache _cache;
    private readonly bool _attachStopEvidenceFinalizer;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _missingPodFirstSeen = new(StringComparer.Ordinal);
    private readonly object _createLocksGate = new();
    private readonly Dictionary<string, RefCountedLock> _createLocks = new(StringComparer.Ordinal);
    internal TimeSpan CreateLockTimeoutForTests { get; set; } = TimeSpan.FromSeconds(60);
    internal TimeSpan MissingPodGracePeriod { get; set; } = DefaultMissingPodGracePeriod;
    internal Func<DateTimeOffset> ClockForTests { get; set; } = () => DateTimeOffset.UtcNow;
    internal bool AttachesStopEvidenceFinalizer => _attachStopEvidenceFinalizer;

    internal int ActiveCreateLockCountForTests
    {
        get
        {
            lock (_createLocksGate) return _createLocks.Count;
        }
    }

    public KubernetesPodManager(IKubernetesPodOperations ops, KubernetesSettings settings, ScriptPodTemplateProvider templateProvider = null, ImagePullSecretManager pullSecretManager = null, PodStateCache cache = null, bool attachStopEvidenceFinalizer = true)
    {
        _ops = ops;
        _settings = settings;
        _templateProvider = templateProvider;
        _pullSecretManager = pullSecretManager;
        _cache = cache;
        _attachStopEvidenceFinalizer = attachStopEvidenceFinalizer;
    }

    private string ResolveNamespace(string? targetNamespace) => targetNamespace ?? _settings.TentacleNamespace;

    private const string ActivationVolume = "squid-script-activation";

    internal static bool HasActivationVolume(V1Pod pod)
        => pod.Spec?.Volumes?.Any(volume => volume.Name == ActivationVolume) == true;

    internal static string GetScriptPodName(string ticketId) => $"squid-script-{ticketId[..12]}";

    public string CreatePod(string ticketId, string? targetNamespace = null, Dictionary<string, string>? additionalLabels = null, string? keySecretName = null)
        => CreatePod(ticketId, targetNamespace, additionalLabels, ledger: null, keySecretName: keySecretName, onPodAvailable: null);

    internal string CreatePod(string ticketId, string? targetNamespace, Dictionary<string, string>? additionalLabels, ScriptTombstoneStore? ledger)
        => CreatePod(ticketId, targetNamespace, additionalLabels, ledger, keySecretName: null, onPodAvailable: null);

    internal string CreatePod(
        string ticketId,
        string? targetNamespace,
        Dictionary<string, string>? additionalLabels,
        ScriptTombstoneStore? ledger,
        string? keySecretName,
        Action<V1Pod>? onPodAvailable)
    {
        var lockEntry = AcquireCreateLockEntry(ticketId);
        var acquired = false;

        try
        {
            if (!lockEntry.Semaphore.Wait(CreateLockTimeoutForTests))
                throw new TimeoutException($"Timed out waiting {CreateLockTimeoutForTests.TotalSeconds:0}s for pod creation lock for ticket {ticketId}");
            acquired = true;

            var ns = ResolveNamespace(targetNamespace);
            var podName = GetScriptPodName(ticketId);

            var existingPod = FindPodByTicket(ticketId, targetNamespace);

            if (existingPod != null)
            {
                if (ledger != null)
                    ledger.RecordLaunchIntent(ticketId);

                V1Pod? existing;
                try { existing = ReadPodForStop(existingPod, ns); }
                catch (Exception ex) when (ledger == null && onPodAvailable == null)
                {
                    Log.Warning(ex, "Cannot check phase of existing pod {PodName}, reusing it", existingPod);
                    return existingPod;
                }

                // Ordinary deployments recreate a terminal Pod. A strict launch must never be replayed.
                if (ledger == null && existing?.Status?.Phase is "Succeeded" or "Failed"
                    && IsScriptPodFor(existing, ticketId) && !HasActivationVolume(existing)
                    && existing.Metadata.Finalizers?.Contains(ScriptStopEvidenceFinalizer) != true)
                {
                    if (!DeletePod(existingPod, ns, null, existing.Metadata.Uid))
                        throw new IOException($"Could not retire terminal script pod {existingPod} before relaunch.");
                }
                else
                {
                    if (existing != null && ledger != null) ObservePod(ticketId, existing, ledger);
                    if (existing != null) onPodAvailable?.Invoke(existing);
                    return existingPod;
                }
            }

            var pod = BuildPodSpec(podName, ticketId, ns, additionalLabels, keySecretName, attachStopEvidenceFinalizer: ledger != null);
            string? activationName = null;
            if (ledger != null)
            {
                activationName = $"squid-script-activation-{Guid.NewGuid():N}";
                RequireActivation(pod, activationName);
                ledger.RecordPodActivationName(ticketId, activationName);
                ledger.RecordLaunchIntent(ticketId);
            }
            var created = _ops.CreatePod(pod, ns);
            if (ledger != null)
            {
                if (created != null) ObservePod(ticketId, created, ledger);
                if (!RequiresActivation(created, ticketId, activationName!))
                {
                    // The response did not establish that the kubelet must
                    // wait. Require termination evidence for the returned Pod.
                    ledger.RecordPodActivationIntent(ticketId);
                    throw new IOException("The Kubernetes API did not confirm the required script Pod activation volume.");
                }
            }

            if (created != null) onPodAvailable?.Invoke(created);

            if (ledger != null)
            {
                // Publish activation intent first. Cancellation publishes its
                // veto before reading the intent. At least one party sees the
                // other's marker, including across restarts on the same PVC.
                ledger.RecordPodActivationIntent(ticketId);
                if (ledger.IsPodActivationBlocked(ticketId) || ledger.IsStartFenced(ticketId))
                    throw new OperationCanceledException("The script Pod was fenced before activation.");
                _ops.ActivateScriptPod(created, ns, activationName!);
            }

            Log.Information("Created script pod {PodName} for ticket {TicketId} in namespace {Namespace}", podName, ticketId, ns);

            return podName;
        }
        finally
        {
            if (acquired)
                lockEntry.Semaphore.Release();
            ReleaseCreateLockEntry(ticketId, lockEntry);
        }
    }

    private RefCountedLock AcquireCreateLockEntry(string ticketId)
    {
        lock (_createLocksGate)
        {
            if (!_createLocks.TryGetValue(ticketId, out var entry))
            {
                entry = new RefCountedLock();
                _createLocks[ticketId] = entry;
            }

            entry.RefCount++;
            return entry;
        }
    }

    private void ReleaseCreateLockEntry(string ticketId, RefCountedLock entry)
    {
        var dispose = false;
        lock (_createLocksGate)
        {
            if (--entry.RefCount == 0)
            {
                _createLocks.Remove(ticketId);
                dispose = true;
            }
        }

        if (dispose)
            entry.Semaphore.Dispose();
    }

    private static void RequireActivation(V1Pod pod, string activationName)
    {
        pod.Spec.Volumes.Add(new V1Volume
        {
            Name = ActivationVolume,
            ConfigMap = new V1ConfigMapVolumeSource { Name = activationName, Optional = false }
        });
        pod.Spec.Containers.Single(container => container.Name == "script").VolumeMounts.Add(
            new V1VolumeMount { Name = ActivationVolume, MountPath = "/var/run/squid-script-activation", ReadOnlyProperty = true });
    }

    /// <summary>The pod's UID, which an owner reference needs; null when the pod cannot be read.</summary>
    public string? TryGetPodUid(string podName, string? targetNamespace = null)
    {
        try
        {
            return _ops.ReadPodStatus(podName, ResolveNamespace(targetNamespace))?.Metadata?.Uid;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read the UID of pod {PodName}", podName);
            return null;
        }
    }

    public string? FindPodByTicket(string ticketId, string? targetNamespace = null)
    {
        if (_cache != null && _cache.TryGetPodByTicket(ticketId, out var cached))
            return cached.Metadata?.Name;

        try
        {
            var ns = ResolveNamespace(targetNamespace);
            var labelSelector = $"squid.io/ticket-id={ticketId}";
            var pods = _ops.ListPods(ns, labelSelector);

            var existing = pods?.Items?.FirstOrDefault();

            return existing?.Metadata?.Name;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to search for existing pod with ticket {TicketId}", ticketId);
            return null;
        }
    }

    // A failed list cannot corroborate a 404. Ask the API directly before releasing isolation.
    internal bool ConfirmNoPodForTicket(string ticketId)
    {
        try
        {
            return _ops.ListPods(_settings.TentacleNamespace, $"squid.io/ticket-id={ticketId}")?.Items?.Count == 0;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not verify absence of the script pod for ticket {TicketId}", ticketId);
            return false;
        }
    }

    public string? GetPodPhase(string podName, string? targetNamespace = null)
    {
        var ns = ResolveNamespace(targetNamespace);

        if (_cache != null && _cache.TryGetPod(podName, out var cached, ns))
            return cached.Status?.Phase;

        try
        {
            var pod = _ops.ReadPodStatus(podName, ns);
            return pod?.Status?.Phase;
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            Log.Warning("Pod {PodName} not found", podName);
            return PhaseNotFound;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read phase for pod {PodName}, treating as Running", podName);
            return null;
        }
    }

    public int GetPodExitCode(string podName, string? targetNamespace = null)
    {
        try
        {
            var ns = ResolveNamespace(targetNamespace);
            var pod = _ops.ReadPodStatus(podName, ns);

            var containerStatus = pod?.Status?.ContainerStatuses?.FirstOrDefault(c => c.Name == "script");

            if (containerStatus?.State?.Terminated == null)
            {
                Log.Warning("Pod {PodName} container 'script' has no Terminated state", podName);
                return ScriptExitCodes.PodNotFound;
            }

            return containerStatus.State.Terminated.ExitCode;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read exit code for pod {PodName}", podName);
            return ScriptExitCodes.PodNotFound;
        }
    }

    public string ReadPodLogs(string podName, DateTime? sinceTime = null, string? targetNamespace = null)
    {
        try
        {
            var ns = ResolveNamespace(targetNamespace);
            using var stream = _ops.ReadPodLog(podName, ns, "script", sinceTime);
            using var reader = new StreamReader(stream);

            return reader.ReadToEnd();
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.BadRequest && ex.Response.Content?.Contains("PodInitializing") == true)
        {
            Log.Debug("Pod {PodName} container not ready yet (PodInitializing)", podName);
            return string.Empty;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read logs for pod {PodName}", podName);
            return string.Empty;
        }
    }

    public void DeletePod(string podName, int? gracePeriodSeconds = null, string? targetNamespace = null)
    {
        try
        {
            var ns = ResolveNamespace(targetNamespace);
            var pod = ReadPodForStop(podName, ns);
            if (pod == null) return;
            if (string.IsNullOrWhiteSpace(pod.Metadata?.Uid))
            {
                Log.Warning("Refusing to delete pod {PodName} without a UID precondition", podName);
                return;
            }
            _ops.DeletePod(podName, ns, gracePeriodSeconds, pod.Metadata.Uid);

            Log.Information("Deleted script pod {PodName} (gracePeriod={GracePeriod})", podName, gracePeriodSeconds?.ToString() ?? "default");
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            Log.Debug("Pod {PodName} already deleted", podName);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete pod {PodName}", podName);
        }
    }

    internal bool DeletePod(string podName, string ns, int? gracePeriodSeconds, string expectedUid)
    {
        if (string.IsNullOrWhiteSpace(expectedUid)) return false;

        try { _ops.DeletePod(podName, ns, gracePeriodSeconds, expectedUid); }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to delete pod {PodName} with UID {PodUid}", podName, expectedUid);
            return false;
        }
        return true;
    }

    internal void DeleteObservedPod(V1Pod pod, int? gracePeriodSeconds)
        => DeletePod(pod.Metadata.Name, ResolveNamespace(pod.Metadata.NamespaceProperty), gracePeriodSeconds, pod.Metadata.Uid);

    internal bool RecordPodStopEvidence(string ticketId, V1Pod pod, ScriptTombstoneStore ledger)
    {
        if (!HasStopped(pod) || ledger.ReadPodStopObservations(ticketId)
                .Any(item => item.Name == pod.Metadata?.Name && item.Uid != pod.Metadata?.Uid)
            || !ObservePod(ticketId, pod, ledger))
            return false;

        ledger.RecordPodExit(ticketId, pod.Metadata.Uid);
        return true;
    }

    private static bool ObservePod(string ticketId, V1Pod pod, ScriptTombstoneStore ledger)
    {
        if (!IsScriptPodFor(pod, ticketId) || string.IsNullOrWhiteSpace(pod.Metadata.Name)
            || string.IsNullOrWhiteSpace(pod.Metadata.Uid) || string.IsNullOrWhiteSpace(pod.Metadata.ResourceVersion))
            return false;

        ledger.RecordPodObservation(ticketId, new PodStopObservation(pod.Metadata.Name, pod.Metadata.Uid, pod.Metadata.ResourceVersion));
        return true;
    }

    internal bool RetireStoppedScriptPod(string ticketId, V1Pod pod, string ns, ScriptTombstoneStore ledger, int? gracePeriodSeconds = 0)
    {
        if (!RecordPodStopEvidence(ticketId, pod, ledger)) return false;

        return DeleteStoppedPod(pod, ns, gracePeriodSeconds);
    }

    internal bool DeleteStoppedPod(V1Pod pod, string ns, int? gracePeriodSeconds)
    {
        var released = pod.Metadata.Finalizers?.Contains(ScriptStopEvidenceFinalizer) != true
            || ReleaseScriptStopFinalizer(pod.Metadata.Name, ns, pod.Metadata.Uid);
        var deletionRequested = pod.Metadata.DeletionTimestamp != null
            || DeletePod(pod.Metadata.Name, ns, gracePeriodSeconds, pod.Metadata.Uid);
        return released && deletionRequested;
    }

    internal bool TryRecordStoppedPodByName(string ticketId, string podName, ScriptTombstoneStore ledger, out V1Pod? pod)
    {
        pod = null;
        try
        {
            pod = ReadPodForStop(podName, ResolveNamespace(null));
            return pod != null && RecordPodStopEvidence(ticketId, pod, ledger);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not persist stop evidence for pod {PodName} of ticket {TicketId}", podName, ticketId);
            return false;
        }
    }

    internal bool ReleaseScriptStopFinalizer(string podName, string ns, string uid)
    {
        try { return _ops.RemovePodFinalizer(podName, ns, uid, ScriptStopEvidenceFinalizer); }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { return true; }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not release stop-evidence finalizer for pod {PodName} UID {PodUid}", podName, uid);
            return false;
        }
    }

    internal bool TryStopScriptPod(string ticketId, string? podName, bool mayHaveLaunched, int gracePeriodSeconds,
        ScriptTombstoneStore ledger, out bool knownTicket, string? expectedPodUid = null)
    {
        var ns = ResolveNamespace(null);
        knownTicket = false;

        try
        {
            var activationName = ledger.ReadPodActivationName(ticketId);
            if (activationName != null) ledger.BlockPodActivation(ticketId);
            var activationWasNeverAttempted = activationName != null && !ledger.HasPodActivationIntent(ticketId);
            var previous = ledger.ReadPodStopObservations(ticketId);
            var pod = podName == null ? null : ReadPodForStop(podName, ns);
            // A recovered or already missing pod needs a fresh lookup, as well
            // as the window we recorded before requesting deletion.
            var pods = pod != null ? new[] { pod } : _ops.ListPods(ns, $"squid.io/ticket-id={ticketId}")?.Items;
            if (pods == null) return false;
            if (pods.Count > 0) _missingPodFirstSeen.TryRemove(ticketId, out _);
            if (pods.Any(candidate => !IsScriptPodFor(candidate, ticketId))) return false;
            if (activationWasNeverAttempted && expectedPodUid == null
                && pods.All(candidate => RequiresActivation(candidate, ticketId, activationName!)))
            {
                // A late Pod can bind to a node. The kubelet cannot start it
                // until it mounts the required ConfigMap, whose creation is fenced.
                knownTicket = true;
                var retired = true;
                foreach (var candidate in pods) retired &= RetireBlockedScriptPod(candidate, ticketId, ledger);
                return retired;
            }
            if (expectedPodUid != null && pods.Any(candidate => candidate.Metadata.Uid != expectedPodUid))
                return false;

            foreach (var candidate in pods)
            {
                // A name can now refer to a replacement, even when its labels were copied.
                if (previous.Any(item => item.Name == candidate.Metadata.Name && item.Uid != candidate.Metadata.Uid))
                    return false;
                if (!ObservePod(ticketId, candidate, ledger)) return false;
            }
            var observations = ledger.ReadPodStopObservations(ticketId);
            if (expectedPodUid != null && !observations.Any(observation => observation.Uid == expectedPodUid))
            {
                if (pods.Count == 0 && HasExceededMissingPodGraceWindow(ticketId))
                {
                    Log.Warning("Script pod for ticket {TicketId} (expected UID {PodUid}) has been absent from Kubernetes API for >= {GraceSeconds:F0}s; settling stop",
                        ticketId, expectedPodUid, MissingPodGracePeriod.TotalSeconds);
                    _missingPodFirstSeen.TryRemove(ticketId, out _);
                    knownTicket = true;
                    return true;
                }
                return false;
            }

            knownTicket = observations.Length > 0 || pods.Count > 0;
            if (!knownTicket)
            {
                if (!mayHaveLaunched && podName == null) return true;
                if (pods.Count == 0 && HasExceededMissingPodGraceWindow(ticketId))
                {
                    Log.Warning("Script pod for ticket {TicketId} has been absent from Kubernetes API for >= {GraceSeconds:F0}s (pre-upgrade or externally force-deleted); settling stop",
                        ticketId, MissingPodGracePeriod.TotalSeconds);
                    _missingPodFirstSeen.TryRemove(ticketId, out _);
                    knownTicket = true;
                    return true;
                }
                return false;
            }

            var stopped = true;
            foreach (var current in pods)
                stopped &= RequestPodStop(ticketId, current, ns, gracePeriodSeconds,
                    observations.FirstOrDefault(observation => observation.Uid == current.Metadata.Uid), ledger);

            foreach (var missing in observations.Where(observation => pods.All(p => p.Metadata.Uid != observation.Uid)))
            {
                var confirmed = ledger.HasPodExit(ticketId, missing.Uid)
                    || ConfirmPodStopFromWatchAsync(ticketId, ns, missing, ledger).GetAwaiter().GetResult();
                if (!confirmed && pods.Count == 0 && HasExceededMissingPodGraceWindow(ticketId))
                {
                    Log.Warning("Script pod {PodName} (UID {PodUid}) for ticket {TicketId} has been absent from Kubernetes API for >= {GraceSeconds:F0}s (externally force-deleted or created without stop-evidence finalizer); settling stop",
                        missing.Name, missing.Uid, ticketId, MissingPodGracePeriod.TotalSeconds);
                    ledger.RecordPodExit(ticketId, missing.Uid);
                    confirmed = true;
                }
                stopped &= confirmed;
            }

            if (stopped) _missingPodFirstSeen.TryRemove(ticketId, out _);

            if (!stopped || expectedPodUid == null) return stopped;

            // A 404 here is safe only after the original UID was independently proven stopped.
            var remaining = ReadPodForStop(podName!, ns);
            return remaining == null || (remaining.Metadata.Uid == expectedPodUid
                && remaining.Metadata.Finalizers?.Contains(ScriptStopEvidenceFinalizer) != true);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not confirm termination of script pod for ticket {TicketId}", ticketId);
            return false;
        }
    }

    private bool HasExceededMissingPodGraceWindow(string ticketId)
    {
        var now = ClockForTests();
        var firstSeen = _missingPodFirstSeen.GetOrAdd(ticketId, now);
        return now - firstSeen >= MissingPodGracePeriod;
    }

    private V1Pod? ReadPodForStop(string podName, string ns)
    {
        try
        {
            return _ops.ReadPodStatus(podName, ns);
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    internal V1Pod? RecheckPendingPod(V1Pod observed, string ticketId)
    {
        if (string.IsNullOrEmpty(observed.Metadata.Uid)) return null;

        try
        {
            var current = ReadPodForStop(observed.Metadata.Name, ResolveNamespace(observed.Metadata.NamespaceProperty));
            return IsScriptPodFor(current, ticketId) && current!.Metadata.Uid == observed.Metadata.Uid
                && current.Status?.Phase == "Pending" ? current : null;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not recheck pending pod {PodName} of ticket {TicketId}", observed.Metadata.Name, ticketId);
            return null;
        }
    }

    private bool RequestPodStop(string ticketId, V1Pod pod, string ns, int gracePeriodSeconds, PodStopObservation? observation, ScriptTombstoneStore ledger)
    {
        if (observation != null && ledger.HasPodExit(ticketId, observation.Uid))
        {
            return DeleteStoppedPod(pod, ns, 0);
        }

        if (HasStopped(pod)) return RetireStoppedScriptPod(ticketId, pod, ns, ledger);

        // A delete acknowledgement or 404 does not establish that kubelet has stopped the script.
        if (pod.Metadata.DeletionTimestamp == null)
            DeletePod(pod.Metadata.Name, ns, Math.Max(1, gracePeriodSeconds), pod.Metadata.Uid);

        var current = ReadPodForStop(pod.Metadata.Name, ns);
        if (IsSameStoppedPod(current, ticketId, pod.Metadata.Uid))
            return RetireStoppedScriptPod(ticketId, current!, ns, ledger);

        return observation != null
            && ConfirmPodStopFromWatchAsync(ticketId, ns, observation, ledger).GetAwaiter().GetResult();
    }

    private async Task<bool> ConfirmPodStopFromWatchAsync(string ticketId, string ns, PodStopObservation observation, ScriptTombstoneStore ledger)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await foreach (var (type, pod) in _ops.WatchPodsAsync(ns, $"squid.io/ticket-id={ticketId}", timeout.Token, observation.ResourceVersion).ConfigureAwait(false))
                if (IsSameStoppedPod(pod, ticketId, observation.Uid))
                    return type == k8s.WatchEventType.Deleted ? RecordPodStopEvidence(ticketId, pod, ledger)
                        : RetireStoppedScriptPod(ticketId, pod, ns, ledger);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
        catch (Exception ex) when (ex is k8s.Autorest.HttpOperationException { Response.StatusCode: System.Net.HttpStatusCode.Gone }
                                   or k8s.KubernetesException { Status.Code: 410 })
        {
            var current = _ops.ListPods(ns, $"squid.io/ticket-id={ticketId}")?.Items?
                .FirstOrDefault(candidate => candidate.Metadata?.Uid == observation.Uid);
            return current != null && IsSameStoppedPod(current, ticketId, observation.Uid)
                && RetireStoppedScriptPod(ticketId, current, ns, ledger);
        }

        return false;
    }

    private static bool IsSameStoppedPod(V1Pod? pod, string ticketId, string uid)
        => IsScriptPodFor(pod, ticketId) && pod!.Metadata.Uid == uid && HasStopped(pod);

    private static bool IsScriptPodFor(V1Pod? pod, string ticketId)
        => pod?.Metadata?.Labels?.TryGetValue("squid.io/ticket-id", out var recorded) == true && recorded == ticketId;

    private static bool RequiresActivation(V1Pod? pod, string ticketId, string activationName)
        => IsScriptPodFor(pod, ticketId)
            && pod!.Spec?.Volumes?.Any(volume => volume.Name == ActivationVolume
                && volume.ConfigMap?.Name == activationName && volume.ConfigMap.Optional != true) == true
            && pod.Spec.Containers?.Any(container => container.Name == "script"
                && container.VolumeMounts?.Any(mount => mount.Name == ActivationVolume) == true) == true;

    internal bool RetireBlockedScriptPod(V1Pod pod, string ticketId, ScriptTombstoneStore ledger)
    {
        if (!ScriptTombstoneStore.IsValidTicketId(ticketId) || !ledger.IsPodActivationBlocked(ticketId)
            || ledger.ReadPodActivationName(ticketId) is not { } activationName || !RequiresActivation(pod, ticketId, activationName)
            || (ledger.HasPodActivationIntent(ticketId) && !ledger.HasKnownTicketStop(ticketId)))
            return false;

        return DeleteStoppedPod(pod, ResolveNamespace(pod.Metadata.NamespaceProperty), 0);
    }

    internal static bool HasUncertainExit(V1Pod pod)
    {
        var exit = pod.Status?.ContainerStatuses?.FirstOrDefault(container => container.Name == "script")?.State?.Terminated;
        if (exit?.Reason is "ContainerStatusUnknown" or "NodeLost") return true;

        // A disconnected node can keep executing the script even when Kubernetes reports
        // Failed. Only the script's own exit can resolve that ambiguity for a Never pod.
        return pod.Status?.Reason == "NodeLost" && (exit == null || pod.Spec?.RestartPolicy != "Never");
    }

    private static bool HasStopped(V1Pod pod)
    {
        if (HasUncertainExit(pod)) return false;

        return pod.Status?.Phase == "Succeeded"
            || (pod.Status?.Phase == "Failed" && string.IsNullOrEmpty(pod.Spec?.NodeName))
            // The scheduler cannot bind a still-unassigned Pod once deletion starts.
            || (pod.Status?.Phase == "Pending" && pod.Metadata?.DeletionTimestamp != null
                && pod.Spec is { NodeName: null or "" })
            || (pod.Status?.Phase == "Pending" && pod.Metadata?.DeletionTimestamp != null
                && pod.Spec?.RestartPolicy == "Never" && HasNeverStartedPermanentStartupFailure(pod))
            || (pod.Spec?.RestartPolicy == "Never" && pod.Status?.ContainerStatuses?.Any(
                container => container.Name == "script" && container.State?.Terminated is { Reason: not "ContainerStatusUnknown" }) == true)
            || (pod.Status?.Phase == "Failed" && pod.Spec?.RestartPolicy == "Never" && (
                pod.Status.InitContainerStatuses?.Any(
                    init => init.State?.Terminated is { ExitCode: not 0, Reason: not "ContainerStatusUnknown" }) == true
                || HasNeverStartedScriptContainer(pod)));
    }

    private static bool HasNeverStartedPermanentStartupFailure(V1Pod pod)
    {
        if (!HasNeverStartedScriptContainer(pod)) return false;

        var script = pod.Status?.ContainerStatuses?.FirstOrDefault(c => string.Equals(c.Name, "script", StringComparison.Ordinal));
        if (script?.State?.Waiting?.Reason is { } scriptReason && IsPermanentReason(scriptReason))
            return true;

        var initStatuses = pod.Status?.InitContainerStatuses;
        if (initStatuses == null || initStatuses.Count == 0) return false;
        if (initStatuses.Any(init => init.State?.Running != null || init.State?.Terminated?.Reason == "ContainerStatusUnknown"))
            return false;

        return initStatuses.Any(init => init.State?.Waiting?.Reason is { } initReason && IsPermanentReason(initReason));
    }

    private static bool HasNeverStartedScriptContainer(V1Pod pod)
    {
        var script = pod.Status?.ContainerStatuses?.FirstOrDefault(c => string.Equals(c.Name, "script", StringComparison.Ordinal));
        if (script == null) return true;
        return script.State?.Running == null
            && script.Started != true
            && script.State?.Terminated?.Reason != "ContainerStatusUnknown"
            && script.LastState?.Terminated == null;
    }

    public async Task WaitForPodTerminationAsync(string podName, TimeSpan timeout, string? targetNamespace = null, CancellationToken ct = default)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);

        try
        {
            while (!cts.IsCancellationRequested)
            {
                var phase = GetPodPhase(podName, targetNamespace);

                if (phase is "Succeeded" or "Failed" or PhaseNotFound)
                    return;

                await Task.Delay(1000, cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Timeout expired, not caller cancellation
        }

        Log.Warning("Pod {PodName} did not terminate within {TimeoutSeconds}s", podName, timeout.TotalSeconds);
    }

    public void WaitForPodTermination(string podName, TimeSpan timeout, string? targetNamespace = null)
        => WaitForPodTerminationAsync(podName, timeout, targetNamespace).GetAwaiter().GetResult();

    public ContainerTerminationResult? GetScriptContainerTermination(string podName, string? targetNamespace = null)
    {
        var ns = ResolveNamespace(targetNamespace);
        V1Pod pod;

        if (_cache != null && _cache.TryGetPod(podName, out var cached, ns))
            pod = cached;
        else
        {
            try { pod = _ops.ReadPodStatus(podName, ns); }
            catch (Exception ex)
            {
                Log.Warning(ex, "Failed to read container state for pod {PodName}", podName);
                return null;
            }
        }

        var status = pod?.Status?.ContainerStatuses?.FirstOrDefault(c => c.Name == "script");
        if (status?.State?.Terminated == null) return null;

        return new ContainerTerminationResult(status.State.Terminated.ExitCode, status.State.Terminated.Reason, status.State.Terminated.Message, status.State.Terminated.Signal);
    }

    public string? GetContainerDiagnostics(string podName, string? targetNamespace = null)
    {
        try
        {
            var ns = ResolveNamespace(targetNamespace);
            V1Pod pod;

            if (_cache != null && _cache.TryGetPod(podName, out var cached, ns))
                pod = cached;
            else
                pod = _ops.ReadPodStatus(podName, ns);

            var status = pod?.Status?.ContainerStatuses?.FirstOrDefault(c => c.Name == "script");
            if (status?.State?.Terminated == null) return null;

            var terminated = status.State.Terminated;
            var parts = new List<string>();

            if (!string.IsNullOrEmpty(terminated.Reason))
                parts.Add($"Reason: {terminated.Reason}");
            if (!string.IsNullOrEmpty(terminated.Message))
                parts.Add($"Message: {terminated.Message}");
            if (terminated.Signal.HasValue)
                parts.Add($"Signal: {terminated.Signal}");

            return parts.Count > 0
                ? $"Container 'script' terminated — {string.Join(", ", parts)}"
                : null;
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to read container diagnostics for pod {PodName}", podName);
            return null;
        }
    }

    public PodStartupDiagnostic? GetPodStartupDiagnostics(string podName, string? targetNamespace = null)
    {
        try
        {
            var ns = ResolveNamespace(targetNamespace);
            V1Pod pod;

            if (_cache != null && _cache.TryGetPod(podName, out var cached, ns))
                pod = cached;
            else
                pod = _ops.ReadPodStatus(podName, ns);

            return GetPodStartupDiagnostics(pod);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to read startup diagnostics for pod {PodName}", podName);
            return null;
        }
    }

    internal static PodStartupDiagnostic? GetPodStartupDiagnostics(V1Pod? pod)
        => pod?.Status == null ? null : CheckInitContainerWaiting(pod)
            ?? CheckScriptContainerWaiting(pod) ?? CheckUnschedulable(pod);

    private static bool IsNormalWaitingReason(string reason)
    {
        return reason is "PodInitializing" or "ContainerCreating";
    }

    private static PodStartupDiagnostic? CheckInitContainerWaiting(V1Pod pod)
    {
        if (pod.Status.InitContainerStatuses == null) return null;

        foreach (var init in pod.Status.InitContainerStatuses)
        {
            var waiting = init.State?.Waiting;
            if (waiting?.Reason == null) continue;
            if (IsNormalWaitingReason(waiting.Reason)) continue;

            return new PodStartupDiagnostic(
                waiting.Reason,
                $"Init container '{init.Name}' — {waiting.Reason}: {waiting.Message ?? "no details"}",
                IsPermanentReason(waiting.Reason));
        }

        return null;
    }

    private static PodStartupDiagnostic? CheckScriptContainerWaiting(V1Pod pod)
    {
        var script = pod.Status.ContainerStatuses?.FirstOrDefault(c => c.Name == "script");
        var waiting = script?.State?.Waiting;

        if (waiting?.Reason == null) return null;
        if (IsNormalWaitingReason(waiting.Reason)) return null;

        return new PodStartupDiagnostic(
            waiting.Reason,
            $"Container 'script' — {waiting.Reason}: {waiting.Message ?? "no details"}",
            IsPermanentReason(waiting.Reason));
    }

    private static PodStartupDiagnostic? CheckUnschedulable(V1Pod pod)
    {
        var condition = pod.Status.Conditions?.FirstOrDefault(c => c.Type == "PodScheduled" && c.Status == "False");
        if (condition == null) return null;

        return new PodStartupDiagnostic(
            condition.Reason ?? "Unschedulable",
            $"Pod scheduling failed — {condition.Reason ?? "Unschedulable"}: {condition.Message ?? "no details"}",
            IsPermanentReason(condition.Reason ?? "Unschedulable"));
    }

    private static bool IsPermanentReason(string reason)
    {
        return reason is "CreateContainerConfigError" or "InvalidImageName" or "RunContainerError" or "CreateContainerError";
    }

    public bool NamespaceExists(string ns) => _ops.NamespaceExists(ns);

    public List<V1Pod> ListManagedPods()
    {
        var labelSelector = "app.kubernetes.io/managed-by=kubernetes-agent";

        if (!string.IsNullOrEmpty(_settings.ReleaseName))
            labelSelector += $",app.kubernetes.io/instance={_settings.ReleaseName}";

        var pods = _ops.ListPods(_settings.TentacleNamespace, labelSelector);

        return pods.Items.ToList();
    }
}

public record ContainerTerminationResult(int ExitCode, string? Reason, string? Message = null, long? Signal = null);

public record PodStartupDiagnostic(string Reason, string Message, bool IsPermanent);
