using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Channels;

public interface IChannelDataProvider : IScopedDependency
{
    Task AddChannelAsync(Channel channel, bool forceSave = true, CancellationToken cancellationToken = default);

    Task UpdateChannelAsync(Channel channel, bool forceSave = true, CancellationToken cancellationToken = default);

    Task DeleteChannelsAsync(List<Channel> channels, bool forceSave = true, CancellationToken cancellationToken = default);

    Task<(int count, List<Channel>)> GetChannelPagingAsync(int? projectId = null, int? spaceId = null, string keyword = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default);

    Task<PagedResult<Channel>> GetChannelPageAsync(int? projectId, int spaceId, string keyword, int skip, int take, CancellationToken cancellationToken = default);

    Task<List<Channel>> GetChannelsAsync(List<int> ids, CancellationToken cancellationToken);

    Task<Channel> GetChannelByIdAsync(int channelId, CancellationToken cancellationToken = default);

    Task<Channel> GetChannelByIdInSpaceAsync(int channelId, int spaceId, CancellationToken cancellationToken = default);

    Task<List<Channel>> GetChannelsByProjectIdAsync(int projectId, CancellationToken ct = default);

    Task<Channel> GetDefaultChannelByProjectIdAsync(int projectId, CancellationToken ct = default);

    /// <summary>The default channel's id of each project that has one, by project id.</summary>
    Task<Dictionary<int, int>> GetDefaultChannelIdsByProjectIdsAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct = default);
}

public class ChannelDataProvider(IUnitOfWork unitOfWork, IRepository repository, IResourceScopeFilter scopeFilter) : IChannelDataProvider
{
    public async Task AddChannelAsync(Channel channel, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.InsertAsync(channel, cancellationToken).ConfigureAwait(false);
        
        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateChannelAsync(Channel channel, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.UpdateAsync(channel, cancellationToken).ConfigureAwait(false);
        
        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteChannelsAsync(List<Channel> channels, bool forceSave = true, CancellationToken cancellationToken = default)
    {
        await repository.DeleteAllAsync(channels, cancellationToken).ConfigureAwait(false);
        
        if (forceSave) await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(int count, List<Channel>)> GetChannelPagingAsync(int? projectId = null, int? spaceId = null, string keyword = null, int? pageIndex = null, int? pageSize = null, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(projectId, spaceId, keyword, cancellationToken).ConfigureAwait(false);

        var count = await query.CountAsync(cancellationToken).ConfigureAwait(false);

        query = query.OrderByDescending(c => c.Id);

        if (pageIndex.HasValue && pageIndex.Value > 0 && pageSize.HasValue && pageSize.Value > 0)
            query = query.Skip((pageIndex.Value - 1) * pageSize.Value).Take(pageSize.Value);

        return (count, await query.ToListAsync(cancellationToken).ConfigureAwait(false));
    }

    public async Task<PagedResult<Channel>> GetChannelPageAsync(int? projectId, int spaceId, string keyword, int skip, int take, CancellationToken cancellationToken = default)
    {
        var query = await BuildListQueryAsync(projectId, spaceId, keyword, cancellationToken).ConfigureAwait(false);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query.OrderByDescending(c => c.Id).Skip(skip).Take(take).ToListAsync(cancellationToken).ConfigureAwait(false);

        return new PagedResult<Channel> { Items = items, TotalCount = totalCount };
    }

    // The project, space, keyword and role-scope filters every channel list shares; each list adds only its own ordering and paging.
    private async Task<IQueryable<Channel>> BuildListQueryAsync(int? projectId, int? spaceId, string keyword, CancellationToken cancellationToken)
    {
        var query = repository.Query<Channel>();

        if (projectId.HasValue)
            query = query.Where(c => c.ProjectId == projectId.Value);

        if (spaceId.HasValue)
            query = query.Where(c => c.SpaceId == spaceId.Value);

        if (!string.IsNullOrWhiteSpace(keyword))
            query = query.Where(c => c.Name.Contains(keyword));

        return await scopeFilter.RestrictAsync(query, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Channel>> GetChannelsAsync(List<int> ids, CancellationToken cancellationToken)
    {
        return await repository.Query<Channel>()
            .Where(c => ids.Contains(c.Id))
            .ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<Channel> GetChannelByIdAsync(int channelId, CancellationToken cancellationToken = default)
    {
        return await repository.GetByIdAsync<Channel>(channelId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Channel> GetChannelByIdInSpaceAsync(int channelId, int spaceId, CancellationToken cancellationToken = default)
    {
        return await repository.Query<Channel>(c => c.Id == channelId && c.SpaceId == spaceId).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<Channel>> GetChannelsByProjectIdAsync(int projectId, CancellationToken ct = default)
    {
        return await repository.Query<Channel>(c => c.ProjectId == projectId)
            .ToListAsync(ct).ConfigureAwait(false);
    }

    public async Task<Channel> GetDefaultChannelByProjectIdAsync(int projectId, CancellationToken ct = default)
    {
        return await repository.Query<Channel>(c => c.ProjectId == projectId && c.IsDefault)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    public async Task<Dictionary<int, int>> GetDefaultChannelIdsByProjectIdsAsync(IReadOnlyCollection<int> projectIds, CancellationToken ct = default)
    {
        if (projectIds.Count == 0) return new Dictionary<int, int>();

        var defaults = await repository.QueryNoTracking<Channel>(c => projectIds.Contains(c.ProjectId) && c.IsDefault).Select(c => new { c.ProjectId, c.Id }).ToListAsync(ct).ConfigureAwait(false);

        return defaults.GroupBy(c => c.ProjectId).ToDictionary(g => g.Key, g => g.Min(c => c.Id));
    }
}
