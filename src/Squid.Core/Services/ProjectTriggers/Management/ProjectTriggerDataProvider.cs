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

    Task<ProjectTrigger> GetForEditAsync(Project project, int triggerId, CancellationToken ct);

    Task SaveRevisionAsync(
        ProjectTrigger trigger, bool resetState, Func<ProjectTrigger, ProjectTriggerState> createInitialState, CancellationToken ct);

    Task<PagedResult<ProjectTriggerSummaryDto>> ListAsync(
        Project project, int skip, int take, CancellationToken ct);

    Task<(ProjectTriggerDto Model, string ConfigurationJson)> DetailAsync(
        Project project, int triggerId, CancellationToken ct);

    Task<PagedResult<ProjectTriggerRunDto>> HistoryAsync(
        Project project, int triggerId, int skip, int take,
        Action<ProjectTriggerRunDto, string, string> enrichItem, CancellationToken ct);

    Task<bool> IsExecutionUserActiveAsync(int userId, CancellationToken ct);

    Task<Project> GetProjectAsync(int projectId, CancellationToken ct);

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

    public async Task AddAsync(ProjectTrigger trigger, CancellationToken ct)
    {
        await _repository.InsertAsync(trigger, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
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
            await using var transaction = resetState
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
        var rows = await ReadRows(page, createReleaseConfigurationOnly: true).ToListAsync(ct).ConfigureAwait(false);
        await ApplyChannelSummaryAsync(project, rows, ct).ConfigureAwait(false);

        return new PagedResult<ProjectTriggerSummaryDto>
        {
            TotalCount = count,
            Items = rows.OrderBy(r => r.Model.Id).Select(r => (ProjectTriggerSummaryDto)r.Model).ToList()
        };
    }

    public async Task<(ProjectTriggerDto Model, string ConfigurationJson)> DetailAsync(
        Project project, int triggerId, CancellationToken ct)
    {
        var trigger = VisibleTriggers(project).Where(t => t.Id == triggerId);
        var row = await ReadRows(trigger, createReleaseConfigurationOnly: false).SingleOrDefaultAsync(ct).ConfigureAwait(false)
            ?? throw new ProjectTriggerNotFoundException();

        await ApplyChannelSummaryAsync(project, [row], ct).ConfigureAwait(false);
        if (row.Model.ActionType == ProjectTriggerActions.CreateRelease)
            await AttachLastReleaseAsync(row.Model, triggerId, ct).ConfigureAwait(false);

        return (row.Model, row.ConfigurationJson);
    }

    private async Task ApplyChannelSummaryAsync(Project project, List<ReadRow> rows, CancellationToken ct)
    {
        foreach (var row in rows.Where(r => r.Model.ActionType == ProjectTriggerActions.CreateRelease))
        {
            if (string.IsNullOrWhiteSpace(row.ConfigurationJson)) continue;
            try
            {
                using var document = JsonDocument.Parse(row.ConfigurationJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object) continue;
                foreach (var property in document.RootElement.EnumerateObject())
                    if (string.Equals(property.Name, "channelId", StringComparison.OrdinalIgnoreCase)
                        && property.Value.ValueKind == JsonValueKind.Number && property.Value.TryGetInt32(out var id) && id > 0)
                    {
                        row.Model.ChannelId = id;
                        break;
                    }
            }
            catch (JsonException) { /* The detail read handles an invalid stored configuration. */ }
        }

        var ids = rows.Select(row => row.Model.ChannelId).OfType<int>().Distinct().ToArray();
        if (ids.Length == 0) return;

        var names = await _repository.QueryNoTracking<Channel>(c => c.SpaceId == project.SpaceId
                && c.ProjectId == project.Id && ids.Contains(c.Id))
            .Select(c => new { c.Id, c.Name }).ToDictionaryAsync(c => c.Id, c => c.Name, ct).ConfigureAwait(false);
        foreach (var row in rows)
            if (row.Model.ChannelId is int id && names.TryGetValue(id, out var name)) row.Model.ChannelName = name;
    }

    private async Task AttachLastReleaseAsync(ProjectTriggerDto model, int triggerId, CancellationToken ct)
    {
        // The latest release may sit outside the first history page, so read it directly from runs.
        var releaseId = await _repository.QueryNoTracking<ProjectTriggerRun>()
            .Where(r => r.TriggerId == triggerId && r.ReleaseId != null
                && r.ActionType == ProjectTriggerActions.CreateRelease && r.Status == ProjectTriggerRunStatuses.ReleaseCreated)
            .OrderByDescending(r => r.ObservedAt).ThenByDescending(r => r.Id)
            .Select(r => r.ReleaseId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

        if (releaseId is not int id) return;

        var release = await _repository.QueryNoTracking<Release>().SingleOrDefaultAsync(r => r.Id == id, ct)
            .ConfigureAwait(false);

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

    private IQueryable<ReadRow> ReadRows(IQueryable<ProjectTrigger> triggers, bool createReleaseConfigurationOnly)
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
               }, !createReleaseConfigurationOnly || t.ActionType == ProjectTriggerActions.CreateRelease ? t.ConfigurationJson : null);
    }

    private sealed record ReadRow(ProjectTriggerDto Model, string ConfigurationJson);
}
