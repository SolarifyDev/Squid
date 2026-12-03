using System.Text.Json;
using System.Text.Json.Nodes;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Serilog;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.DeploymentExecution.Ssh;

/// <summary>What a machine's endpoint holds after a learn attempt: the fingerprint, whether THIS call wrote it, and whether the operator configured it (strict) rather than Squid having learned it (advisory).</summary>
public sealed record SshHostKeyLearnResult(string Fingerprint, bool Written, bool Configured = false);

/// <summary>Records the host key a target presented on its first connection, so later connections can verify it.</summary>
public interface ISshHostKeyStore : IScopedDependency
{
    /// <summary>
    /// Records <paramref name="presentedFingerprint"/> as the machine's LEARNED fingerprint when the operator configured none and nothing was learned yet,
    /// and returns what the endpoint holds afterwards. Only the first of any number of concurrent callers writes; the others get that winner's fingerprint.
    /// The operator's own (strict) fingerprint is never written.
    /// </summary>
    Task<SshHostKeyLearnResult> LearnAsync(int machineId, string presentedFingerprint, CancellationToken ct);
}

public sealed class SshHostKeyStore : ISshHostKeyStore
{
    internal const int MaxAttempts = 8;

    private readonly ILifetimeScope _scope;

    public SshHostKeyStore(ILifetimeScope scope)
    {
        _scope = scope;
    }

    public async Task<SshHostKeyLearnResult> LearnAsync(int machineId, string presentedFingerprint, CancellationToken ct)
    {
        // Its own scope = its own database context: a deployment connects to several machines in parallel inside one scope.
        await using var scope = _scope.BeginLifetimeScope();
        var repository = scope.Resolve<IRepository>();

        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            var json = await LoadEndpointAsync(repository, machineId, ct).ConfigureAwait(false);

            if (json == null) return new SshHostKeyLearnResult(null, false);

            var endpoint = EndpointVariableFactory.TryDeserialize<SshEndpointDto>(json);

            if (!string.IsNullOrEmpty(endpoint?.Fingerprint)) return new SshHostKeyLearnResult(endpoint.Fingerprint, false, true);

            if (!string.IsNullOrEmpty(endpoint?.LearnedFingerprint)) return new SshHostKeyLearnResult(endpoint.LearnedFingerprint, false);

            if (await TryRecordAsync(repository, machineId, json, presentedFingerprint, ct).ConfigureAwait(false))
                return new SshHostKeyLearnResult(presentedFingerprint, true);
        }

        throw new InvalidOperationException($"Could not record the SSH host key on machine {machineId}: its endpoint kept changing under the update");
    }

    private static Task<string> LoadEndpointAsync(IRepository repository, int machineId, CancellationToken ct)
    {
        return repository.QueryNoTracking<Machine>(m => m.Id == machineId).Select(m => m.Endpoint).FirstOrDefaultAsync(ct);
    }

    // Compare-and-set on the exact endpoint that was read: a concurrent learner, or an operator edit, changes it and this updates no row.
    private static async Task<bool> TryRecordAsync(IRepository repository, int machineId, string json, string fingerprint, CancellationToken ct)
    {
        var updated = SshEndpointFingerprint.With(json, fingerprint);

        var rows = await repository.ExecuteUpdateAsync<Machine>(m => m.Id == machineId && m.Endpoint == json, s => s.SetProperty(m => m.Endpoint, updated), ct).ConfigureAwait(false);

        if (rows == 1) Log.Information("[SSH] Recorded learned host key {Fingerprint} on machine {MachineId}", fingerprint, machineId);

        return rows == 1;
    }
}

/// <summary>Sets the learned fingerprint inside an SSH endpoint's JSON without touching any other field (the operator's fingerprint, the encrypted proxy password and unknown fields all survive).</summary>
internal static class SshEndpointFingerprint
{
    private const string PropertyName = nameof(SshEndpointDto.LearnedFingerprint);

    public static string With(string endpointJson, string fingerprint)
    {
        var endpoint = JsonNode.Parse(endpointJson).AsObject();
        var existing = endpoint.Where(p => string.Equals(p.Key, PropertyName, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList();

        foreach (var key in existing) endpoint[key] = fingerprint;

        if (existing.Count == 0) endpoint[PropertyName] = fingerprint;

        return endpoint.ToJsonString(new JsonSerializerOptions());
    }
}
