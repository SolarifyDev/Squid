using System.Runtime.CompilerServices;
using k8s;
using k8s.Models;
using Serilog;

namespace Squid.Tentacle.Kubernetes;

public class KubernetesPodOperations : IKubernetesPodOperations
{
    private readonly IKubernetes _client;

    public KubernetesPodOperations(IKubernetes client)
    {
        _client = client;
    }

    public V1Pod CreatePod(V1Pod pod, string namespaceParameter)
        => _client.CoreV1.CreateNamespacedPod(pod, namespaceParameter);

    public void ActivateScriptPod(V1Pod pod, string namespaceParameter, string configMapName)
    {
        if (string.IsNullOrEmpty(pod.Metadata.Uid))
            throw new IOException("Cannot activate a script Pod without its UID.");

        _client.CoreV1.CreateNamespacedConfigMap(new V1ConfigMap
        {
            Metadata = new V1ObjectMeta
            {
                Name = configMapName,
                OwnerReferences = [new V1OwnerReference("v1", "Pod", pod.Metadata.Name, pod.Metadata.Uid)]
            }
        }, namespaceParameter);
    }

    public V1Pod ReadPodStatus(string name, string namespaceParameter)
        => _client.CoreV1.ReadNamespacedPodStatus(name, namespaceParameter);

    public Stream ReadPodLog(string name, string namespaceParameter, string container, DateTime? sinceTime = null)
    {
        int? sinceSeconds = null;

        if (sinceTime.HasValue)
        {
            var elapsed = (int)(DateTime.UtcNow - sinceTime.Value).TotalSeconds;
            sinceSeconds = Math.Max(elapsed, 1);
        }

        return _client.CoreV1.ReadNamespacedPodLog(name, namespaceParameter, container: container, sinceSeconds: sinceSeconds);
    }

    public Stream ReadPodLogFollow(string name, string namespaceParameter, string container, DateTime? sinceTime = null)
    {
        int? sinceSeconds = null;

        if (sinceTime.HasValue)
        {
            var elapsed = (int)(DateTime.UtcNow - sinceTime.Value).TotalSeconds;
            sinceSeconds = Math.Max(elapsed, 1);
        }

        return _client.CoreV1.ReadNamespacedPodLog(name, namespaceParameter, container: container, sinceSeconds: sinceSeconds, follow: true);
    }

    public void DeletePod(string name, string namespaceParameter, int? gracePeriodSeconds = null)
    {
        V1Pod pod;
        try { pod = _client.CoreV1.ReadNamespacedPod(name, namespaceParameter); }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { return; }
        if (string.IsNullOrEmpty(pod.Metadata?.Uid)) throw new InvalidOperationException($"Cannot safely delete pod {name} without its UID.");
        DeletePod(name, namespaceParameter, gracePeriodSeconds, pod.Metadata.Uid);
    }

    public void DeletePod(string name, string namespaceParameter, int? gracePeriodSeconds, string uidPrecondition)
    {
        if (string.IsNullOrWhiteSpace(uidPrecondition)) throw new ArgumentException("A Pod UID precondition is required.", nameof(uidPrecondition));

        _client.CoreV1.DeleteNamespacedPod(name, namespaceParameter, body: new V1DeleteOptions
        {
            GracePeriodSeconds = gracePeriodSeconds,
            Preconditions = new V1Preconditions { Uid = uidPrecondition }
        });
    }

    internal const int FinalizerPatchMaxAttempts = 5;

    public bool RemovePodFinalizer(string name, string namespaceParameter, string uid, string finalizer)
    {
        for (var attempt = 1; attempt <= FinalizerPatchMaxAttempts; attempt++)
        {
            V1Pod pod;
            try
            {
                pod = _client.CoreV1.ReadNamespacedPod(name, namespaceParameter);
            }
            catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return true;
            }

            if (pod.Metadata?.Uid != uid) return false;

            var finalizers = pod.Metadata.Finalizers ?? [];
            var index = finalizers.IndexOf(finalizer);
            if (index < 0) return true;
            if (string.IsNullOrEmpty(pod.Metadata.ResourceVersion)) return false;

            var patch = new object[]
            {
                new { op = "test", path = "/metadata/uid", value = uid },
                new { op = "test", path = "/metadata/resourceVersion", value = pod.Metadata.ResourceVersion },
                new { op = "remove", path = $"/metadata/finalizers/{index}" }
            };

            try
            {
                var patched = _client.CoreV1.PatchNamespacedPod(new V1Patch(patch, V1Patch.PatchType.JsonPatch), name, namespaceParameter);
                return patched.Metadata?.Uid == uid && patched.Metadata.Finalizers?.Contains(finalizer) != true;
            }
            catch (k8s.Autorest.HttpOperationException ex) when (ex.Response?.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return true;
            }
            catch (k8s.Autorest.HttpOperationException ex) when (IsFinalizerPatchConflict(ex.Response?.StatusCode) && attempt < FinalizerPatchMaxAttempts)
            {
                Log.Debug("Retrying finalizer removal for pod {PodName} after HTTP {StatusCode} (attempt {Attempt}/{MaxAttempts})",
                    name, (int)ex.Response!.StatusCode, attempt, FinalizerPatchMaxAttempts);
            }
        }

        return false;
    }

    private static bool IsFinalizerPatchConflict(System.Net.HttpStatusCode? statusCode)
        => statusCode is System.Net.HttpStatusCode.Conflict or System.Net.HttpStatusCode.UnprocessableEntity;

    public V1PodList ListPods(string namespaceParameter, string labelSelector)
        => _client.CoreV1.ListNamespacedPod(namespaceParameter, labelSelector: labelSelector);

    public Corev1EventList ListEvents(string namespaceParameter, string fieldSelector = null, string labelSelector = null)
        => _client.CoreV1.ListNamespacedEvent(namespaceParameter, fieldSelector: fieldSelector, labelSelector: labelSelector);

    public V1ConfigMap CreateOrReplaceConfigMap(V1ConfigMap configMap, string namespaceParameter)
    {
        try
        {
            return _client.CoreV1.ReplaceNamespacedConfigMap(configMap, configMap.Metadata.Name, namespaceParameter);
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return _client.CoreV1.CreateNamespacedConfigMap(configMap, namespaceParameter);
        }
    }

    public V1Secret CreateOrReplaceSecret(V1Secret secret, string namespaceParameter)
    {
        try
        {
            return _client.CoreV1.ReplaceNamespacedSecret(secret, secret.Metadata.Name, namespaceParameter);
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return _client.CoreV1.CreateNamespacedSecret(secret, namespaceParameter);
        }
    }

    public void DeleteConfigMap(string name, string namespaceParameter)
        => _client.CoreV1.DeleteNamespacedConfigMap(name, namespaceParameter);

    public void DeleteSecret(string name, string namespaceParameter)
        => _client.CoreV1.DeleteNamespacedSecret(name, namespaceParameter);

    public V1PodDisruptionBudget? ReadPodDisruptionBudget(string name, string namespaceParameter)
    {
        try
        {
            return _client.PolicyV1.ReadNamespacedPodDisruptionBudget(name, namespaceParameter);
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public V1PodDisruptionBudget CreatePodDisruptionBudget(V1PodDisruptionBudget pdb, string namespaceParameter)
        => _client.PolicyV1.CreateNamespacedPodDisruptionBudget(pdb, namespaceParameter);

    public V1ConfigMapList ListConfigMaps(string namespaceParameter, string labelSelector)
        => _client.CoreV1.ListNamespacedConfigMap(namespaceParameter, labelSelector: labelSelector);

    public V1SecretList ListSecrets(string namespaceParameter, string labelSelector)
        => _client.CoreV1.ListNamespacedSecret(namespaceParameter, labelSelector: labelSelector);

    public bool NamespaceExists(string name)
    {
        try
        {
            _client.CoreV1.ReadNamespace(name);
            return true;
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
        catch (k8s.Autorest.HttpOperationException ex) when (ex.Response.StatusCode == System.Net.HttpStatusCode.Forbidden)
        {
            Log.Warning("Insufficient permissions to check namespace '{Namespace}', assuming it exists", name);
            return true;
        }
    }

    public async IAsyncEnumerable<(WatchEventType, V1Pod)> WatchPodsAsync(string namespaceParameter, string labelSelector, [EnumeratorCancellation] CancellationToken ct, string resourceVersion = null)
    {
        var response = _client.CoreV1.ListNamespacedPodWithHttpMessagesAsync(namespaceParameter, labelSelector: labelSelector, resourceVersion: resourceVersion, watch: true, cancellationToken: ct);

        await foreach (var (type, pod) in response.WatchAsync<V1Pod, V1PodList>(cancellationToken: ct).ConfigureAwait(false))
        {
            yield return (type, pod);
        }
    }

    public async IAsyncEnumerable<(WatchEventType, Corev1Event)> WatchEventsAsync(string namespaceParameter, string fieldSelector, [EnumeratorCancellation] CancellationToken ct, string resourceVersion = null)
    {
        var response = _client.CoreV1.ListNamespacedEventWithHttpMessagesAsync(namespaceParameter, fieldSelector: fieldSelector, resourceVersion: resourceVersion, watch: true, cancellationToken: ct);

        await foreach (var (type, evt) in response.WatchAsync<Corev1Event, Corev1EventList>(cancellationToken: ct).ConfigureAwait(false))
        {
            yield return (type, evt);
        }
    }
}
