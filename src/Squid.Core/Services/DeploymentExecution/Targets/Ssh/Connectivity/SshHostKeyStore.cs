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

/// <summary>What a machine's endpoint pins after a learn attempt: the stored fingerprint, and whether THIS call wrote it.</summary>
public sealed record SshHostKeyLearnResult(string Fingerprint, bool Written);

/// <summary>Records the host key a target presented on its first connection, so later connections can verify it.</summary>
public interface ISshHostKeyStore : IScopedDependency
{
    /// <summary>
    /// Records <paramref name="presentedFingerprint"/> on the machine's endpoint when it has none, and returns what the endpoint pins
    /// afterwards. Only the first of any number of concurrent callers writes; the others get that winner's fingerprint to compare against.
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

            var pinned = SshEndpointFingerprint.Read(json);

            if (!string.IsNullOrEmpty(pinned)) return new SshHostKeyLearnResult(pinned, false);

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

        if (rows == 1) Log.Information("[SSH] Recorded host key {Fingerprint} on machine {MachineId}", fingerprint, machineId);

        return rows == 1;
    }
}

/// <summary>Reads and sets the fingerprint inside an SSH endpoint's JSON without touching any other field (the proxy password stays encrypted, unknown fields survive).</summary>
internal static class SshEndpointFingerprint
{
    private const string PropertyName = nameof(SshEndpointDto.Fingerprint);

    public static string Read(string endpointJson) => EndpointVariableFactory.TryDeserialize<SshEndpointDto>(endpointJson)?.Fingerprint;

    public static string With(string endpointJson, string fingerprint)
    {
        var endpoint = JsonNode.Parse(endpointJson).AsObject();
        var existing = endpoint.Where(p => string.Equals(p.Key, PropertyName, StringComparison.OrdinalIgnoreCase)).Select(p => p.Key).ToList();

        foreach (var key in existing) endpoint[key] = fingerprint;

        if (existing.Count == 0) endpoint[PropertyName] = fingerprint;

        return endpoint.ToJsonString(new JsonSerializerOptions());
    }
}
