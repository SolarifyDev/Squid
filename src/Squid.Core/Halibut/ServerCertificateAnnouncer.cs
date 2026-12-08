using System.Collections.Concurrent;
using Halibut;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Contracts.Tentacle;

namespace Squid.Core.Halibut;

/// <summary>
/// During a server-certificate rotation, tells an agent which certificates to trust. It runs on the response of a capabilities probe
/// the health check already made, so it adds no probe of its own, and sends nothing unless the probe shows the agent can be told
/// (it hosts the service) and needs telling (it does not trust everything the server vouches for, or still trusts a retired
/// certificate). A server with no rotation configured therefore never sends anything.
/// </summary>
public interface IServerCertificateAnnouncer : IScopedDependency
{
    /// <summary>Never throws: an agent that cannot be reached or refuses is simply not confirmed, and the next probe retries.</summary>
    Task AnnounceIfNeededAsync(int machineId, ServiceEndPoint endpoint, CapabilitiesResponse response, CancellationToken ct);
}

public sealed class ServerCertificateAnnouncer : IServerCertificateAnnouncer
{
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    private readonly IServerCertificateIdentity _identity;
    private readonly IServerCertificateClientFactory _clients;
    private readonly IServerCertificateAnnouncementMemo _memo;

    public ServerCertificateAnnouncer(IServerCertificateIdentity identity, IServerCertificateClientFactory clients, IServerCertificateAnnouncementMemo memo)
    {
        _identity = identity;
        _clients = clients;
        _memo = memo;
    }

    public async Task AnnounceIfNeededAsync(int machineId, ServiceEndPoint endpoint, CapabilitiesResponse response, CancellationToken ct)
    {
        try
        {
            var reported = ServerCertificateRotationPolicy.ReportedTrust(response);

            if (!ServerCertificateRotationPolicy.NeedsAnnouncement(_identity, ServerCertificateRotationPolicy.AdvertisesService(response), reported)) return;

            var announcement = ServerCertificateRotationPolicy.BuildAnnouncement(_identity);

            if (!_memo.ShouldSend(machineId, announcement, reported)) return;

            await SendAsync(machineId, endpoint, announcement, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not tell machine {MachineId} which server certificates to trust; the next health check retries", machineId);
        }
    }

    // A failed send must not be remembered as sent, or the retry would wait out the memo.
    private async Task<ServerCertificateAnnouncementResponse> AnnounceOrForgetAsync(int machineId, IAsyncServerCertificateService client, ServerCertificateAnnouncement announcement, CancellationToken ct)
    {
        try
        {
            return await client.AnnounceAsync(announcement).WaitAsync(CallTimeout, ct).ConfigureAwait(false);
        }
        catch
        {
            _memo.Forget(machineId);

            throw;
        }
    }

    private async Task SendAsync(int machineId, ServiceEndPoint endpoint, ServerCertificateAnnouncement announcement, CancellationToken ct)
    {
        var client = _clients.CreateServerCertificateClient(endpoint);

        var result = await AnnounceOrForgetAsync(machineId, client, announcement, ct).ConfigureAwait(false);

        Log.Information("Told machine {MachineId} which server certificates to trust; it now trusts {Count}", machineId, result?.TrustedThumbprints?.Count ?? 0);
    }
}

/// <summary>Remembers, per machine, what was last announced to it and when, so a health check that runs again before the agent's (cached) report catches up does not announce again.</summary>
public interface IServerCertificateAnnouncementMemo : ISingletonDependency
{
    bool ShouldSend(int machineId, ServerCertificateAnnouncement announcement, IReadOnlyList<string> reported);

    void Forget(int machineId);
}

public sealed class ServerCertificateAnnouncementMemo : IServerCertificateAnnouncementMemo
{
    internal static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(10);

    private readonly ConcurrentDictionary<int, (string Key, DateTimeOffset At)> _sent = new();
    private readonly TimeProvider _time;

    public ServerCertificateAnnouncementMemo() : this(TimeProvider.System) { }

    internal ServerCertificateAnnouncementMemo(TimeProvider time) => _time = time;

    public bool ShouldSend(int machineId, ServerCertificateAnnouncement announcement, IReadOnlyList<string> reported)
    {
        var key = $"{announcement.Current}|{string.Join(",", announcement.Next)}|{string.Join(",", announcement.Retired)}|{string.Join(",", reported.OrderBy(r => r, StringComparer.Ordinal))}";
        var now = _time.GetUtcNow();

        if (_sent.TryGetValue(machineId, out var last) && last.Key == key && now - last.At < RetryAfter) return false;

        _sent[machineId] = (key, now);

        return true;
    }

    public void Forget(int machineId) => _sent.TryRemove(machineId, out _);
}
