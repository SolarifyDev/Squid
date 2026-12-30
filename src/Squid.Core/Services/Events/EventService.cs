using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Constants.Events;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Events;
using Squid.Message.Response;

namespace Squid.Core.Services.Events;

public class EventService : IEventService
{
    private const int MaxPageSize = 100;

    private readonly IRepository _repository;
    private readonly ICurrentUser _currentUser;
    private readonly IRequestProvenanceAccessor _provenance;
    private readonly IResourceScopeFilter _scopeFilter;

    public EventService(IRepository repository, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, IResourceScopeFilter scopeFilter)
    {
        _repository = repository;
        _currentUser = currentUser;
        _provenance = provenance;
        _scopeFilter = scopeFilter;
    }

    public async Task RecordAsync(RecordEventRequest request, CancellationToken cancellationToken = default)
    {
        // Document snapshots (the EventDocumentSnapshot side table) are written by
        // the document-audit path in a later step, where the saved event id is
        // available to link them. PR-1 records the event itself.
        await _repository.InsertAsync(EventFactory.Build(request, _currentUser, _provenance.Current), cancellationToken).ConfigureAwait(false);
    }

    public async Task<GetEventsResponseData> GetEventsAsync(GetEventsRequest request, CancellationToken cancellationToken = default)
    {
        if (!request.SpaceId.HasValue) return new GetEventsResponseData();

        var take = Math.Clamp(request.Take, 1, MaxPageSize);

        var query = await _scopeFilter.RestrictAsync(BuildFilteredQuery(request), cancellationToken).ConfigureAwait(false);

        var rows = await query
            .OrderByDescending(e => e.Id)
            .Take(take + 1)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        var apiKeyHints = await LoadApiKeyHintsAsync(rows, cancellationToken).ConfigureAwait(false);

        return BuildPage(rows, take, apiKeyHints);
    }

    public async Task<PagedResult<EventDto>> ListEventsAsync(ListEventsRequest request, CancellationToken cancellationToken = default)
    {
        var query = await _scopeFilter.RestrictAsync(BuildFilteredQuery(request), cancellationToken).ConfigureAwait(false);

        var totalCount = await query.CountAsync(cancellationToken).ConfigureAwait(false);
        var rows = await query.OrderByDescending(e => e.Id).Skip(request.Skip).Take(request.Take).ToListAsync(cancellationToken).ConfigureAwait(false);

        var apiKeyHints = await LoadApiKeyHintsAsync(rows, cancellationToken).ConfigureAwait(false);

        return new PagedResult<EventDto> { Items = rows.Select(e => ToDto(e, apiKeyHints)).ToList(), TotalCount = totalCount };
    }

    public async Task<int> PruneByServerTaskIdsAsync(IReadOnlyCollection<int> serverTaskIds, CancellationToken cancellationToken = default)
    {
        if (serverTaskIds is null || serverTaskIds.Count == 0) return 0;

        // event_document_snapshot rows cascade via the FK (ON DELETE CASCADE).
        return await _repository.ExecuteDeleteAsync<Event>(e => e.ServerTaskId != null && serverTaskIds.Contains(e.ServerTaskId.Value), cancellationToken).ConfigureAwait(false);
    }

    private IQueryable<Event> BuildFilteredQuery(IEventFilter request)
    {
        var query = _repository.QueryNoTracking<Event>(e => e.SpaceId == request.SpaceId!.Value);

        if (request.ProjectId.HasValue) query = query.Where(e => e.ProjectId == request.ProjectId);
        if (request.ReleaseId.HasValue) query = query.Where(e => e.ReleaseId == request.ReleaseId);
        if (request.DeploymentId.HasValue) query = query.Where(e => e.DeploymentId == request.DeploymentId);
        if (request.EnvironmentId.HasValue) query = query.Where(e => e.EnvironmentId == request.EnvironmentId);
        if (request.MachineId.HasValue) query = query.Where(e => e.MachineId == request.MachineId);
        if (request.DocumentId.HasValue) query = query.Where(e => e.DocumentId == request.DocumentId);
        if (!string.IsNullOrWhiteSpace(request.DocumentType)) query = query.Where(e => EF.Functions.JsonContains(e.ReferencesJson, DocumentTypeFilter(request.DocumentType)));
        if (request.BeforeId.HasValue) query = query.Where(e => e.Id < request.BeforeId.Value);

        return query;
    }

    private static string DocumentTypeFilter(string documentType) => JsonSerializer.Serialize(new { DocumentType = documentType });

    private async Task<Dictionary<int, string>> LoadApiKeyHintsAsync(List<Event> rows, CancellationToken cancellationToken)
    {
        var keyIds = rows.Where(e => e.ApiKeyId.HasValue).Select(e => e.ApiKeyId.Value).Distinct().ToList();

        if (keyIds.Count == 0) return new Dictionary<int, string>();

        return await _repository.QueryNoTracking<UserAccountApiKey>(k => keyIds.Contains(k.Id)).ToDictionaryAsync(k => k.Id, k => k.KeyHint, cancellationToken).ConfigureAwait(false);
    }

    private static GetEventsResponseData BuildPage(List<Event> rows, int take, Dictionary<int, string> apiKeyHints)
    {
        var hasMore = rows.Count > take;
        var page = hasMore ? rows.Take(take).ToList() : rows;

        return new GetEventsResponseData
        {
            Events = page.Select(e => ToDto(e, apiKeyHints)).ToList(),
            HasMore = hasMore,
            NextCursor = hasMore && page.Count > 0 ? page[^1].Id : null
        };
    }

    private static EventDto ToDto(Event e, Dictionary<int, string> apiKeyHints)
    {
        var descriptor = EventCategoryRegistry.Describe(e.Category);

        return new EventDto
        {
            Id = e.Id,
            Category = (int)e.Category,
            CategoryName = descriptor.DisplayName,
            MessageTemplate = descriptor.MessageTemplate,
            ReferencesJson = e.ReferencesJson,
            SpaceId = e.SpaceId,
            ProjectId = e.ProjectId,
            ReleaseId = e.ReleaseId,
            DeploymentId = e.DeploymentId,
            EnvironmentId = e.EnvironmentId,
            MachineId = e.MachineId,
            ServerTaskId = e.ServerTaskId,
            DocumentId = e.DocumentId,
            UserId = e.UserId,
            Username = e.Username,
            EstablishedWith = (int)e.EstablishedWith,
            EstablishedWithName = DescribeEstablishedWith(e.EstablishedWith),
            UserAgent = e.UserAgent,
            Occurred = e.Occurred,
            ApiKeyId = e.ApiKeyId,
            ApiKeyHint = ApiKeyHintOf(e, apiKeyHints)
        };
    }

    private static string ApiKeyHintOf(Event e, Dictionary<int, string> apiKeyHints) => e.ApiKeyId.HasValue ? apiKeyHints.GetValueOrDefault(e.ApiKeyId.Value) : null;

    private static string DescribeEstablishedWith(EventIdentityEstablishedWith value) => value switch
    {
        EventIdentityEstablishedWith.SessionCookie => "Session cookie",
        EventIdentityEstablishedWith.ApiKey => "API key",
        EventIdentityEstablishedWith.Cli => "Command-line or tools",
        EventIdentityEstablishedWith.SignInChallenge => "Sign-in challenge",
        _ => "Server"
    };
}
