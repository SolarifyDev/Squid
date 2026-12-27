using Squid.Core.Persistence.Db;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Models.Deployments.Runbook;
using SpaceEntity = Squid.Core.Persistence.Entities.Deployments.Space;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppRunRetentionService : IScopedDependency
{
    /// <summary>What the space chose; <see cref="RunbookRunRetentionMode.Default"/> when nobody did.</summary>
    Task<RunbookRunRetentionPolicy> GetAsync(int spaceId, CancellationToken ct);

    Task<RunbookRunRetentionPolicy> SetAsync(int spaceId, RunbookRunRetentionPolicy policy, CancellationToken ct);
}

public sealed class AppRunRetentionService(IRepository repository) : IAppRunRetentionService
{
    private static readonly RunbookRunRetentionPolicy NotChosen = new(RunbookRunRetentionMode.Default);

    public async Task<RunbookRunRetentionPolicy> GetAsync(int spaceId, CancellationToken ct)
    {
        var space = await repository.QueryNoTracking<SpaceEntity>(s => s.Id == spaceId).Select(s => new { s.AppRunRetentionPolicy }).SingleOrDefaultAsync(ct).ConfigureAwait(false) ?? throw new SpaceNotFoundException(spaceId);

        return space.AppRunRetentionPolicy ?? NotChosen;
    }

    // Only this column: whoever saves the rest of the space at the same moment keeps what they wrote.
    public async Task<RunbookRunRetentionPolicy> SetAsync(int spaceId, RunbookRunRetentionPolicy policy, CancellationToken ct)
    {
        var changed = await repository.Query<SpaceEntity>(s => s.Id == spaceId).ExecuteUpdateAsync(s => s.SetProperty(x => x.AppRunRetentionPolicy, policy), ct).ConfigureAwait(false);

        return changed == 1 ? policy : throw new SpaceNotFoundException(spaceId);
    }
}
