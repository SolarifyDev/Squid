using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Response;

namespace Squid.Core.Services.ProjectTriggers.Management;

public interface IProjectTriggerDataProvider : IScopedDependency
{
    Task AddAsync(ProjectTrigger trigger, CancellationToken ct);

    Task AddAsync(ProjectTrigger trigger, Func<ProjectTrigger, ProjectTriggerState> createInitialState, CancellationToken ct);

    Task<ProjectTrigger> GetForEditAsync(Project project, int triggerId, CancellationToken ct);

    Task SaveRevisionAsync(
        ProjectTrigger trigger, bool resetState, Func<ProjectTrigger, ProjectTriggerState> createInitialState, CancellationToken ct);

    Task<PagedResult<ProjectTriggerSummaryDto>> ListAsync(
        Project project, int skip, int take, CancellationToken ct);

    Task<(ProjectTriggerDto Model, string ConfigurationJson)> DetailAsync(
        Project project, int triggerId, CancellationToken ct);

    Task ApplyLastReleaseAsync(ProjectTriggerDto model, CancellationToken ct);

    Task<PagedResult<ProjectTriggerRunDto>> HistoryAsync(
        Project project, int triggerId, int skip, int take,
        Action<ProjectTriggerRunDto, string, string> enrichItem, CancellationToken ct);

    Task<bool> IsExecutionUserActiveAsync(int userId, CancellationToken ct);

    Task<Project> GetProjectAsync(int projectId, CancellationToken ct);

    Task<ProjectTrigger> GetNoTrackingAsync(Project project, int triggerId, CancellationToken ct);

    Task<string> GetChannelNameAsync(int channelId, int projectId, int spaceId, CancellationToken ct);

    Task<Dictionary<int, string>> GetEnvironmentNamesAsync(IReadOnlyCollection<int> environmentIds, int spaceId, CancellationToken ct);

    Task<List<int>> GetSpaceEnvironmentIdsAsync(int spaceId, CancellationToken ct);

    Task<bool> HasChannelAsync(int channelId, int projectId, int spaceId, CancellationToken ct);

    Task<int> CountEnvironmentsAsync(int[] environmentIds, int spaceId, CancellationToken ct);
}

public sealed class ProjectTriggerDataProvider : IProjectTriggerDataProvider
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;

    public ProjectTriggerDataProvider(IRepository repository, IUnitOfWork unitOfWork)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
    }

    public Task AddAsync(ProjectTrigger trigger, CancellationToken ct) => AddAsync(trigger, null, ct);

    public async Task AddAsync(
        ProjectTrigger trigger, Func<ProjectTrigger, ProjectTriggerState> createInitialState, CancellationToken ct)
    {
        var needsTransaction = createInitialState != null && _repository.Database.CurrentTransaction == null;
        await using var transaction = needsTransaction
            ? await _repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
            : null;

        await _repository.InsertAsync(trigger, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        var initialState = createInitialState?.Invoke(trigger);
        if (initialState != null)
        {
            await _repository.InsertAsync(initialState, ct).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }

        if (transaction != null)
            await transaction.CommitAsync(ct).ConfigureAwait(false);
    }

    public async Task<ProjectTrigger> GetForEditAsync(Project project, int triggerId, CancellationToken ct)
    {
        return await _repository.Query<ProjectTrigger>().SingleOrDefaultAsync(t =>
            t.Id == triggerId && t.ProjectId == project.Id && t.SpaceId == project.SpaceId && !t.IsDeleted, ct)
            .ConfigureAwait(false) ?? throw new ProjectTriggerNotFoundException();
    }

    public async Task SaveRevisionAsync(
        ProjectTrigger trigger, bool resetState, Func<ProjectTrigger, ProjectTriggerState> createInitialState, CancellationToken ct)
    {
        // Take the concurrency-checked row lock before removing cursors. Runs keep their occurrence keys.
        try
        {
            var needsTransaction = resetState && _repository.Database.CurrentTransaction == null;
            await using var transaction = needsTransaction
                ? await _repository.Database.BeginTransactionAsync(ct).ConfigureAwait(false)
                : null;

            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            if (resetState)
            {
                await _repository.ExecuteDeleteAsync<ProjectTriggerState>(s => s.TriggerId == trigger.Id, ct)
                    .ConfigureAwait(false);

                var initialState = createInitialState?.Invoke(trigger);
                if (initialState != null)
                {
                    await _repository.InsertAsync(initialState, ct).ConfigureAwait(false);
                    await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
                }

                if (transaction != null)
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            _repository.Detach(trigger);

            throw new ProjectTriggerRevisionConflictException();
        }
        catch
        {
            _repository.Detach(trigger);

            throw;
        }
    }

    public async Task<PagedResult<ProjectTriggerSummaryDto>> ListAsync(
        Project project, int skip, int take, CancellationToken ct)
    {
        var triggers = VisibleTriggers(project);
        var count = await triggers.CountAsync(ct).ConfigureAwait(false);
        var page = triggers.OrderBy(t => t.Id).Skip(skip).Take(take);
        var rows = await ReadRows(page, includeConfiguration: true, createReleaseConfigurationOnly: true).ToListAsync(ct).ConfigureAwait(false);

        await ApplyChannelSummaryAsync(project, rows, ct).ConfigureAwait(false);
        ApplySourceSummary(rows);

        return new PagedResult<ProjectTriggerSummaryDto>
        {
            TotalCount = count,
            Items = rows.OrderBy(r => r.Model.Id).Select(r => (ProjectTriggerSummaryDto)r.Model).ToList()
        };
    }

    private async Task ApplyChannelSummaryAsync(Project project, List<ReadRow> rows, CancellationToken ct)
    {
        var channelIds = new Dictionary<ReadRow, int>();

        foreach (var row in rows)
        {
            if (row.Model.ActionType != ProjectTriggerActions.CreateRelease
                || ReadChannelId(row.ConfigurationJson) is not int channelId)
                continue;

            row.Model.ChannelId = channelId;
            channelIds[row] = channelId;
        }

        if (channelIds.Count == 0) return;

        var ids = channelIds.Values.Distinct().ToList();
        var names = await _repository.QueryNoTracking<Channel>()
            .Where(c => c.SpaceId == project.SpaceId && c.ProjectId == project.Id && ids.Contains(c.Id))
            .Select(c => new { c.Id, c.Name })
            .ToDictionaryAsync(c => c.Id, c => c.Name, ct).ConfigureAwait(false);

        foreach (var (row, id) in channelIds)
        {
            if (names.TryGetValue(id, out var name)) row.Model.ChannelName = name;
        }
    }

    /// <summary>List rows carry only the source bindings the list page renders; the full configuration stays on the detail endpoint.</summary>
    private static void ApplySourceSummary(List<ReadRow> rows)
    {
        foreach (var row in rows)
        {
            if (row.Model.TriggerType != ProjectTriggerTypes.ExternalFeed
                || row.Model.ActionType != ProjectTriggerActions.CreateRelease)
                continue;

            row.Model.Sources = ReadSources(row.ConfigurationJson);
        }
    }

    private static List<ProjectTriggerSourceSummaryDto> ReadSources(string configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson)) return null;

        try
        {
            using var document = JsonDocument.Parse(configurationJson);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object) return null;

            if (root.TryGetProperty("sources", out var sources) && sources.ValueKind == JsonValueKind.Array)
                return sources.EnumerateArray().Select(ReadSource).OfType<ProjectTriggerSourceSummaryDto>().ToList();

            // Older single-source payloads still render; saving upgrades them to sources[].
            if (root.TryGetProperty("actionName", out var action) && action.ValueKind == JsonValueKind.String)
            {
                var single = ReadSource(root);
                return single == null ? null : new List<ProjectTriggerSourceSummaryDto> { single };
            }
        }
        catch (JsonException)
        {
            // An unreadable configuration is surfaced through isAvailable/configuration on the detail endpoint.
        }

        return null;
    }

    private static ProjectTriggerSourceSummaryDto ReadSource(JsonElement source)
    {
        if (source.ValueKind != JsonValueKind.Object
            || !source.TryGetProperty("actionName", out var action) || action.ValueKind != JsonValueKind.String)
            return null;

        return new ProjectTriggerSourceSummaryDto
        {
            ActionName = action.GetString(),
            PackageReferenceName = source.TryGetProperty("packageReferenceName", out var reference)
                && reference.ValueKind == JsonValueKind.String ? reference.GetString() : string.Empty
        };
    }

    private static int? ReadChannelId(string configurationJson)
    {
        if (string.IsNullOrWhiteSpace(configurationJson)) return null;

        try
        {
            using var document = JsonDocument.Parse(configurationJson);

            if (document.RootElement.ValueKind != JsonValueKind.Object) return null;

            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "channelId", StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.Number
                    && property.Value.TryGetInt32(out var channelId) && channelId > 0)
                    return channelId;
            }
        }
        catch (JsonException)
        {
            // An unreadable configuration is surfaced through isAvailable/configuration on the detail endpoint.
        }

        return null;
    }

    public async Task<(ProjectTriggerDto Model, string ConfigurationJson)> DetailAsync(
        Project project, int triggerId, CancellationToken ct)
    {
        var trigger = VisibleTriggers(project).Where(t => t.Id == triggerId);
        var row = await ReadRows(trigger, includeConfiguration: true).SingleOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw new ProjectTriggerNotFoundException();

        await ApplyChannelSummaryAsync(project, [row], ct).ConfigureAwait(false);

        return (row.Model, row.ConfigurationJson);
    }

    public async Task ApplyLastReleaseAsync(ProjectTriggerDto model, CancellationToken ct)
    {
        // A retry can create its release after a more recently observed run.
        var release = await (from run in _repository.QueryNoTracking<ProjectTriggerRun>()
                             join created in _repository.QueryNoTracking<Release>() on run.ReleaseId equals created.Id
                             where run.TriggerId == model.Id && run.ActionType == ProjectTriggerActions.CreateRelease
                                 && run.Status == ProjectTriggerRunStatuses.ReleaseCreated
                                 && created.ProjectId == model.ProjectId && created.SpaceId == model.SpaceId
                             orderby created.CreatedDate descending, created.Id descending
                             select new { created.Id, created.Version, created.CreatedDate })
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (release == null) return;

        model.LastReleaseId = release.Id;
        model.LastReleaseVersion = release.Version;
        model.LastReleaseCreatedAt = release.CreatedDate;
    }

    public async Task<PagedResult<ProjectTriggerRunDto>> HistoryAsync(
        Project project, int triggerId, int skip, int take,
        Action<ProjectTriggerRunDto, string, string> enrichItem, CancellationToken ct)
    {
        // A tombstoned definition still owns its runs. Its original project and space gate every history read.
        if (!await _repository.AnyAsync<ProjectTrigger>(t =>
                t.Id == triggerId && t.ProjectId == project.Id && t.SpaceId == project.SpaceId, ct).ConfigureAwait(false))
            throw new ProjectTriggerNotFoundException();

        var runs = _repository.QueryNoTracking<ProjectTriggerRun>().Where(r => r.TriggerId == triggerId);
        var count = await runs.CountAsync(ct).ConfigureAwait(false);
        var entries = await runs.OrderByDescending(r => r.ObservedAt).ThenByDescending(r => r.Id).Skip(skip).Take(take)
            .Select(r => new
            {
                Model = new ProjectTriggerRunDto
                {
                    Id = r.Id,
                    TriggerId = r.TriggerId,
                    Revision = r.Revision,
                    ExecutionUserId = r.ExecutionUserId,
                    TriggerType = r.TriggerType,
                    ActionType = r.ActionType,
                    ObservedAt = r.ObservedAt,
                    CompletedAt = r.CompletedAt,
                    Status = r.Status,
                    Reason = r.Reason,
                    Attempts = r.Attempts,
                    ReleaseId = r.ReleaseId,
                    DeploymentId = r.DeploymentId,
                    TaskId = r.TaskId
                },
                r.EvidenceJson,
                r.ActionPlanJson
            }).ToListAsync(ct).ConfigureAwait(false);

        if (enrichItem != null)
        {
            foreach (var entry in entries)
                enrichItem(entry.Model, entry.EvidenceJson, entry.ActionPlanJson);
        }

        return new PagedResult<ProjectTriggerRunDto>
        {
            TotalCount = count,
            Items = entries.Select(entry => entry.Model).ToList()
        };
    }

    public async Task<bool> IsExecutionUserActiveAsync(int userId, CancellationToken ct)
    {
        return await _repository.AnyAsync<UserAccount>(u => u.Id == userId && !u.IsDisabled, ct)
            .ConfigureAwait(false);
    }

    public async Task<Project> GetProjectAsync(int projectId, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<Project>().SingleOrDefaultAsync(p => p.Id == projectId, ct)
            .ConfigureAwait(false);
    }

    public async Task<ProjectTrigger> GetNoTrackingAsync(Project project, int triggerId, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<ProjectTrigger>().SingleOrDefaultAsync(t =>
            t.Id == triggerId && t.ProjectId == project.Id && t.SpaceId == project.SpaceId && !t.IsDeleted, ct)
            .ConfigureAwait(false) ?? throw new ProjectTriggerNotFoundException();
    }

    public async Task<string> GetChannelNameAsync(int channelId, int projectId, int spaceId, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<Channel>()
            .Where(c => c.Id == channelId && c.ProjectId == projectId && c.SpaceId == spaceId)
            .Select(c => c.Name)
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<Dictionary<int, string>> GetEnvironmentNamesAsync(IReadOnlyCollection<int> environmentIds, int spaceId, CancellationToken ct)
    {
        var distinct = environmentIds.Where(id => id > 0).Distinct().ToArray();

        if (distinct.Length == 0) return [];

        return await _repository.QueryNoTracking<Persistence.Entities.Deployments.Environment>()
            .Where(e => distinct.Contains(e.Id) && e.SpaceId == spaceId)
            .ToDictionaryAsync(e => e.Id, e => e.Name, ct)
            .ConfigureAwait(false);
    }

    public async Task<List<int>> GetSpaceEnvironmentIdsAsync(int spaceId, CancellationToken ct)
    {
        return await _repository.QueryNoTracking<Persistence.Entities.Deployments.Environment>()
            .Where(e => e.SpaceId == spaceId)
            .OrderBy(e => e.Id)
            .Select(e => e.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    public async Task<bool> HasChannelAsync(int channelId, int projectId, int spaceId, CancellationToken ct)
    {
        return await _repository.AnyAsync<Channel>(c =>
            c.Id == channelId && c.ProjectId == projectId && c.SpaceId == spaceId, ct).ConfigureAwait(false);
    }

    public async Task<int> CountEnvironmentsAsync(int[] environmentIds, int spaceId, CancellationToken ct)
    {
        return await _repository.CountAsync<Persistence.Entities.Deployments.Environment>(e =>
            environmentIds.Contains(e.Id) && e.SpaceId == spaceId, ct).ConfigureAwait(false);
    }

    private IQueryable<ProjectTrigger> VisibleTriggers(Project project)
    {
        return _repository.QueryNoTracking<ProjectTrigger>()
            .Where(t => t.ProjectId == project.Id && t.SpaceId == project.SpaceId && !t.IsDeleted);
    }

    private IQueryable<ReadRow> ReadRows(
        IQueryable<ProjectTrigger> triggers, bool includeConfiguration, bool createReleaseConfigurationOnly = false)
    {
        var states = _repository.QueryNoTracking<ProjectTriggerState>();

        return from t in triggers
               from last in states.Where(s => s.TriggerId == t.Id && s.LastCheckedAt.HasValue)
                   .OrderByDescending(s => s.LastCheckedAt).ThenByDescending(s => s.Id).Take(1).DefaultIfEmpty()
               select new ReadRow(new ProjectTriggerDto
               {
                   Id = t.Id,
                   SpaceId = t.SpaceId,
                   ProjectId = t.ProjectId,
                   Name = t.Name,
                   Description = t.Description,
                   TriggerType = t.TriggerType,
                   ActionType = t.ActionType,
                   IsDisabled = t.IsDisabled,
                   Revision = t.Revision,
                   ExecutionUserId = t.ExecutionUserId,
                   CreatedDate = t.CreatedDate,
                   CreatedBy = t.CreatedBy,
                   LastModifiedDate = t.LastModifiedDate,
                   LastModifiedBy = t.LastModifiedBy,
                   LastCheckedAt = last.LastCheckedAt,
                   LastOutcome = last.LastOutcome,
                   NextDueAt = t.IsDisabled ? null : states.Where(s => s.TriggerId == t.Id).Min(s => s.NextDueAt)
               }, includeConfiguration && (!createReleaseConfigurationOnly
                   || t.ActionType == ProjectTriggerActions.CreateRelease) ? t.ConfigurationJson : null);
    }

    private sealed record ReadRow(ProjectTriggerDto Model, string ConfigurationJson);
}
