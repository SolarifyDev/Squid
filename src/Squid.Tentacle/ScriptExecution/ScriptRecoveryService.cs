using Squid.Message.Constants;
using Squid.Message.Contracts.Tentacle;
using Squid.Tentacle.Configuration;
using Squid.Tentacle.Kubernetes;
using Serilog;
using RFS = Squid.Tentacle.ScriptExecution.ResilientFileSystem;

namespace Squid.Tentacle.ScriptExecution;

public class ScriptRecoveryService
{
    public int RecoverScripts(string workspacePath, ScriptPodService service, KubernetesPodManager podManager, ScriptIsolationMutex mutex)
    {
        if (!RFS.DirectoryExists(workspacePath))
        {
            Log.Debug("Workspace path {Path} does not exist, skipping recovery", workspacePath);
            return 0;
        }

        var directories = RFS.GetDirectories(workspacePath);
        var recoveredCount = 0;

        foreach (var dir in directories)
        {
            var state = ScriptStateFile.TryRead(dir);
            if (state == null) continue;

            try
            {
                RecoverScript(state, dir, service, podManager, mutex);
                recoveredCount++;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Failed to recover script {TicketId}", state.TicketId);
                InjectFailure(state.TicketId, service, "Recovery failed: " + ex.Message);
            }
        }

        if (recoveredCount > 0)
            Log.Information("Recovered {Count} scripts from previous session", recoveredCount);

        return recoveredCount;
    }

    public void RecoverPendingScripts(IKubernetesPodOperations podOps, KubernetesSettings settings, ScriptPodService service)
    {
        try
        {
            var secrets = podOps.ListSecrets(settings.TentacleNamespace, "squid.io/context-type=pending-script");

            if (secrets?.Items == null || secrets.Items.Count == 0)
                return;

            Log.Information("Found {Count} pending script Secrets to recover", secrets.Items.Count);

            foreach (var secret in secrets.Items)
            {
                try
                {
                    var data = secret.StringData ?? new Dictionary<string, string>();

                    if (data.Count == 0 && secret.Data is { Count: > 0 })
                    {
                        data = secret.Data.ToDictionary(
                            kvp => kvp.Key,
                            kvp => System.Text.Encoding.UTF8.GetString(kvp.Value));
                    }

                    data.TryGetValue("ticketId", out var ticketId);
                    data.TryGetValue("scriptBody", out var scriptBody);

                    if (string.IsNullOrEmpty(ticketId) || string.IsNullOrEmpty(scriptBody))
                        continue;

                    data.TryGetValue("isolation", out var isolationStr);
                    Enum.TryParse<ScriptIsolationLevel>(isolationStr, out var isolation);
                    data.TryGetValue("isolationMutexName", out var mutexName);
                    data.TryGetValue("targetNamespace", out var targetNamespace);

                    var command = new StartScriptCommand(
                        new ScriptTicket(ticketId),
                        scriptBody, isolation, TimeSpan.FromMinutes(30),
                        string.IsNullOrEmpty(mutexName) ? null : mutexName,
                        Array.Empty<string>(), null,
                        TimeSpan.Zero)
                    {
                        TargetNamespace = string.IsNullOrEmpty(targetNamespace) ? null : targetNamespace
                    };

                    InjectFailureUnlessReattached(ticketId, service);

                    podOps.DeleteSecret(secret.Metadata.Name, settings.TentacleNamespace);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "Failed to recover pending script from Secret {Name}", secret.Metadata?.Name);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to list pending script Secrets for recovery");
        }
    }

    // A Secret can outlive its queued ticket (the agent stopped before deleting it): a ticket whose pod RecoverScripts re-attached or scheduled for verified stop is not lost.
    private static void InjectFailureUnlessReattached(string ticketId, ScriptPodService service)
    {
        if (service.ActiveScripts.ContainsKey(ticketId) || service.HasPendingPodStop(ticketId))
        {
            Log.Information("Pending script Secret for {TicketId} is stale: its pod was re-attached or pending verified stop, skipping failure injection", ticketId);
            return;
        }

        InjectFailure(ticketId, service, "Pending script could not be recovered: agent restarted while script was queued. Variables and files are no longer available.");

        Log.Information("Injected terminal failure for pending script {TicketId} from Secret", ticketId);
    }

    private static void RecoverScript(ScriptStateFile state, string workDir, ScriptPodService service, KubernetesPodManager podManager, ScriptIsolationMutex mutex)
    {
        if (service.HasInterruptedLaunch(state))
        {
            service.RecoverInterruptedLaunch(state.TicketId, TryReacquireMutex(state, mutex));
            return;
        }

        var timeout = service.ReadPendingPodTimeout(state.TicketId);
        // A strict pod may have a synthetic Failed phase after losing its node. Reattach
        // and reacquire isolation until the normal status/stop path verifies its exit.
        if (timeout != null || state.RequireProcessTreeStop)
        {
            RestoreScriptContext(state, workDir, service, mutex, timeout);
            return;
        }

        var phase = podManager.GetPodPhase(state.PodName);

        if (phase is KubernetesPodManager.PhaseNotFound)
        {
            Log.Information("Recovered script {TicketId}: pod {PodName} not found, injecting terminal result", state.TicketId, state.PodName);
            InjectFailure(state.TicketId, service, "Pod not found after agent restart");
            return;
        }

        if (phase is "Succeeded" or "Failed")
        {
            RecoverCompletedScript(state, workDir, service, podManager, mutex);
            return;
        }

        Log.Information("Recovered script {TicketId}: pod {PodName} still running ({Phase}), rebuilding context", state.TicketId, state.PodName, phase);

        RestoreScriptContext(state, workDir, service, mutex);
    }

    // The pod finished while the agent was down. Re-adopt it like a running pod so the normal
    // GetStatus/CompleteScript path derives the exit code (GetScriptContainerTermination), drains
    // the logs, deletes the pod and cleans the workspace — one code path, no second parser.
    private static void RecoverCompletedScript(ScriptStateFile state, string workDir, ScriptPodService service, KubernetesPodManager podManager, ScriptIsolationMutex mutex)
    {
        var termination = podManager.GetScriptContainerTermination(state.PodName);

        if (termination == null)
        {
            Log.Warning("Recovered script {TicketId}: pod {PodName} completed but container 'script' has no readable terminated state", state.TicketId, state.PodName);
            InjectFailure(state.TicketId, service, "Pod completed during agent restart but the exit code of container 'script' could not be read; the script result is unknown");
            return;
        }

        Log.Information("Recovered script {TicketId}: pod {PodName} already completed (exit code {ExitCode}), restoring real result", state.TicketId, state.PodName, termination.ExitCode);

        RestoreScriptContext(state, workDir, service, mutex);
    }

    private static void RestoreScriptContext(ScriptStateFile state, string workDir, ScriptPodService service, ScriptIsolationMutex mutex,
        PendingPodTimeout? timeout = null)
    {
        var ctx = new ScriptPodContext(state.TicketId, state.PodName, workDir, state.EosMarkerToken);
        ctx.RequireProcessTreeStop = state.RequireProcessTreeStop;
        ctx.PendingTimeout = timeout;
        ctx.LastLogTimestamp = state.LastLogTimestamp;
        ctx.SensitiveValues = service.RecoverSensitiveValues(workDir, state.TicketId, state.PodName);

        var mutexHandle = TryReacquireMutex(state, mutex);

        service.RestoreActiveScript(ctx, mutexHandle);
    }

    private static IDisposable? TryReacquireMutex(ScriptStateFile state, ScriptIsolationMutex mutex)
    {
        var isolation = Enum.TryParse<ScriptIsolationLevel>(state.Isolation, out var level)
            ? level
            : ScriptIsolationLevel.NoIsolation;

        if (mutex.TryAcquire(isolation, state.IsolationMutexName, out var handle) && handle != null)
        {
            Log.Debug("Reacquired {Isolation} mutex for recovered script {TicketId}", state.Isolation, state.TicketId);
            return handle;
        }

        Log.Warning("Could not reacquire mutex for recovered script {TicketId}, proceeding without lock", state.TicketId);
        return null;
    }

    private static void InjectFailure(string ticketId, ScriptPodService service, string message)
    {
        service.InjectLostResult(ticketId, new List<ProcessOutput> { new(ProcessOutputSource.StdErr, message) });
    }
}
