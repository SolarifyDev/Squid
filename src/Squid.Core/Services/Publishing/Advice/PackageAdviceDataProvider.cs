using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>Where a question would go: the host, never its path or key.</summary>
internal sealed record AdviceReceiver(string Provider, string Model);

/// <summary>The reads of the questions about packages.</summary>
internal interface IPackageAdviceDataProvider : IScopedDependency
{
    Task<PackageAdvice> FindAsync(int id, CancellationToken ct);

    /// <summary>The question asked last about this very file itself, not about a publish of it.</summary>
    Task<PackageAdvice> FindLastAsync(BuiltInPackage package, CancellationToken ct);

    /// <summary>The question asked last about this failed publish.</summary>
    Task<PackageAdvice> FindLastOfTaskAsync(int serverTaskId, CancellationToken ct);

    Task<BuiltInPackage> FindPackageAsync(int id, CancellationToken ct);

    /// <summary>Null when no model is set up, tested and switched on. Reads no key, which would cost the work of opening it.</summary>
    Task<AdviceReceiver> FindReceiverAsync(CancellationToken ct);
}

internal sealed class PackageAdviceDataProvider(IRepository repository) : IPackageAdviceDataProvider
{
    public Task<PackageAdvice> FindAsync(int id, CancellationToken ct) => repository.QueryNoTracking<PackageAdvice>(a => a.Id == id).FirstOrDefaultAsync(ct);

    public Task<PackageAdvice> FindLastAsync(BuiltInPackage package, CancellationToken ct) => repository.QueryNoTracking<PackageAdvice>(a => a.BuiltinPackageId == package.Id && a.PackageSha256 == package.Sha256 && a.ServerTaskId == null).OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);

    public Task<PackageAdvice> FindLastOfTaskAsync(int serverTaskId, CancellationToken ct) => repository.QueryNoTracking<PackageAdvice>(a => a.ServerTaskId == serverTaskId).OrderByDescending(a => a.Id).FirstOrDefaultAsync(ct);

    public Task<BuiltInPackage> FindPackageAsync(int id, CancellationToken ct) => repository.QueryNoTracking<BuiltInPackage>(p => p.Id == id).FirstOrDefaultAsync(ct);

    public async Task<AdviceReceiver> FindReceiverAsync(CancellationToken ct)
    {
        var set = await repository.QueryNoTracking<AssistantModelSettings>(s => s.Id == AssistantModelSettings.SingletonId && s.Enabled && s.TestedFingerprint != null).Select(s => new { s.Endpoint, s.Model }).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        return set == null ? null : Of(set.Endpoint, set.Model);
    }

    /// <summary>Null for an address that names no host.</summary>
    public static AdviceReceiver Of(string endpoint, string model) => Uri.TryCreate(endpoint, UriKind.Absolute, out var address) && address.Host.Length > 0 ? new AdviceReceiver(address.Authority, model) : null;
}
