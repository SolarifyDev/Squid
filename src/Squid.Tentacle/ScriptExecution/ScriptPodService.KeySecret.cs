using k8s.Models;
using Serilog;
using Squid.Message.Contracts.Tentacle;

namespace Squid.Tentacle.ScriptExecution;

public partial class ScriptPodService
{
    private const string SensitiveVariablesFileName = "sensitiveVariables.json";

    /// <summary>The decryption password the server sent with the sensitive-variables file, or null when the script has no sensitive variables.</summary>
    private static string? SensitivePasswordOf(StartScriptCommand command)
        => command.Files?.FirstOrDefault(f => string.Equals(Path.GetFileName(f.Name), SensitiveVariablesFileName, StringComparison.Ordinal))?.EncryptionPassword;

    // The Secret is written before the pod (the pod references it); once the pod exists it becomes the Secret's owner, so Kubernetes deletes the Secret with the pod.
    private void OwnKeySecretByPod(string ticketId, string? password, string podName, string? keySecretName)
    {
        if (keySecretName == null) return;

        var uid = _podManager.TryGetPodUid(podName);

        if (string.IsNullOrEmpty(uid)) return;

        _keySecrets.TryUpsert(ticketId, password, new V1OwnerReference { ApiVersion = "v1", Kind = "Pod", Name = podName, Uid = uid });
    }

    private void OwnKeySecretByPod(string ticketId, string? password, V1Pod pod, string? keySecretName)
    {
        if (keySecretName == null) return;

        var podName = pod.Metadata?.Name;
        var uid = pod.Metadata?.Uid;
        if (string.IsNullOrEmpty(podName) || string.IsNullOrEmpty(uid)) return;

        _keySecrets.TryUpsert(ticketId, password, new V1OwnerReference { ApiVersion = "v1", Kind = "Pod", Name = podName, Uid = uid });
    }

    /// <summary>
    /// The values to mask for a script this agent run did not launch (recovery after a restart). The password comes from the script's key Secret; a script
    /// launched by an older agent still has it in a <c>.key</c> file, which is read and then moved into a Secret so it no longer sits on the shared volume.
    /// </summary>
    internal HashSet<string> RecoverSensitiveValues(string workDir, string ticketId, string podName)
    {
        var password = _keySecrets.TryReadPassword(ticketId);
        var values = SensitiveVariableDecryptor.ExtractSensitiveValues(workDir, password);

        if (password == null) MigrateLegacyKeyFile(workDir, ticketId, podName);

        return values;
    }

    private void MigrateLegacyKeyFile(string workDir, string ticketId, string podName)
    {
        var keyFile = Path.Combine(workDir, SensitiveVariablesFileName + ".key");

        try
        {
            if (!File.Exists(keyFile)) return;

            var uid = _podManager.TryGetPodUid(podName);
            var owner = string.IsNullOrEmpty(uid) ? null : new V1OwnerReference { ApiVersion = "v1", Kind = "Pod", Name = podName, Uid = uid };

            if (_keySecrets.TryUpsert(ticketId, File.ReadAllText(keyFile).Trim(), owner) == null) return;

            File.Delete(keyFile);
            Log.Information("Moved the key of running script {TicketId} off the shared workspace into a Secret", ticketId);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not move the legacy key file of script {TicketId} into a Secret; leaving it in place", ticketId);
        }
    }

    /// <summary>Deletes key Secrets whose pod no longer exists; run once at startup, after recovery has re-adopted the surviving pods.</summary>
    public int SweepOrphanedKeySecrets() => _keySecrets.SweepOrphans(ticketId => _podManager.FindPodByTicket(ticketId) != null);
}
