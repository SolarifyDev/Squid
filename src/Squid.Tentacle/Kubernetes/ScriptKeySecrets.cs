using System.Security.Cryptography;
using System.Text;
using k8s.Models;
using Serilog;

namespace Squid.Tentacle.Kubernetes;

/// <summary>
/// The sensitive-variable decryption password of one script pod, held in a short-lived per-job Kubernetes Secret instead of a file on the shared
/// workspace volume (anything that mounts the RWX volume can read a file; a Secret is readable only through the API). The pod references it by
/// <c>secretKeyRef</c> — optional, so a missing Secret never stops a pod from starting — and the Secret is owned by that pod, so Kubernetes deletes it
/// with the pod even if the agent dies first. Every code path that removes a pod also deletes it explicitly, and startup sweeps any that lost their pod.
/// Every operation is best-effort: a failure is logged and never fails a script.
/// </summary>
public class ScriptKeySecrets
{
    public const string ContextTypeLabel = "squid.io/context-type";
    public const string ContextTypeValue = "script-key";
    public const string TicketHashLabel = "squid.io/ticket-hash";
    public const string TicketAnnotation = "squid.io/ticket-id";
    public const string PasswordKey = "password";

    private readonly IKubernetesPodOperations? _ops;
    private readonly string _namespace;

    public ScriptKeySecrets(IKubernetesPodOperations? ops, string ns)
    {
        _ops = ops;
        _namespace = ns;
    }

    /// <summary>A DNS-1123 name derived from the ticket: a ticket may hold upper case or underscores that a Secret name cannot.</summary>
    public static string NameFor(string ticketId) => $"squid-key-{HashOf(ticketId)}";

    public static string HashOf(string ticketId) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ticketId)))[..24].ToLowerInvariant();

    /// <summary>Creates (or replaces) the ticket's Secret, owned by the pod when one is given. Returns the Secret name, or null when none was written.</summary>
    public string? TryUpsert(string ticketId, string? password, V1OwnerReference? owner = null)
    {
        if (_ops == null || string.IsNullOrEmpty(password)) return null;

        try
        {
            _ops.CreateOrReplaceSecret(Build(ticketId, password, owner), _namespace);

            return NameFor(ticketId);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to write the key Secret for script ticket {TicketId}; the script runs without it and its output masking is lost if the agent restarts", ticketId);

            return null;
        }
    }

    public void Delete(string ticketId)
    {
        if (_ops == null) return;

        try
        {
            _ops.DeleteSecret(NameFor(ticketId), _namespace);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Key Secret for script ticket {TicketId} was not deleted (already gone or not deletable)", ticketId);
        }
    }

    public string? TryReadPassword(string ticketId)
    {
        if (_ops == null) return null;

        try
        {
            var secret = _ops.ListSecrets(_namespace, $"{ContextTypeLabel}={ContextTypeValue},{TicketHashLabel}={HashOf(ticketId)}")?.Items?.FirstOrDefault();

            return secret == null ? null : ReadPassword(secret);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to read the key Secret for script ticket {TicketId}", ticketId);

            return null;
        }
    }

    /// <summary>Deletes every key Secret whose ticket has no pod any more (the agent stopped between creating the Secret and the pod, or the pod was removed out of band).</summary>
    public int SweepOrphans(Func<string, bool> podExists)
    {
        if (_ops == null) return 0;

        var removed = 0;

        try
        {
            foreach (var secret in _ops.ListSecrets(_namespace, $"{ContextTypeLabel}={ContextTypeValue}")?.Items ?? new List<V1Secret>())
            {
                string? ticketId = null;
                secret.Metadata?.Annotations?.TryGetValue(TicketAnnotation, out ticketId);

                if (!string.IsNullOrEmpty(ticketId) && podExists(ticketId)) continue;

                _ops.DeleteSecret(secret.Metadata!.Name, _namespace);
                removed++;
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to sweep orphaned script key Secrets");
        }

        return removed;
    }

    internal V1Secret Build(string ticketId, string password, V1OwnerReference? owner) => new()
    {
        Metadata = new V1ObjectMeta
        {
            Name = NameFor(ticketId),
            NamespaceProperty = _namespace,
            Labels = new Dictionary<string, string> { [ContextTypeLabel] = ContextTypeValue, [TicketHashLabel] = HashOf(ticketId) },
            Annotations = new Dictionary<string, string> { [TicketAnnotation] = ticketId },
            OwnerReferences = owner == null ? null : new List<V1OwnerReference> { owner }
        },
        StringData = new Dictionary<string, string> { [PasswordKey] = password },
        Type = "Opaque"
    };

    private static string? ReadPassword(V1Secret secret)
    {
        if (secret.Data != null && secret.Data.TryGetValue(PasswordKey, out var bytes)) return Encoding.UTF8.GetString(bytes);

        return secret.StringData != null && secret.StringData.TryGetValue(PasswordKey, out var text) ? text : null;
    }
}
