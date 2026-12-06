using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Message.Commands.Account;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Squid.Message.Requests;
using Squid.Message.Requests.Account;
using Squid.Message.Response;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>
/// Managing the keys of one user and listing every key in the system. Who may call it is decided before it runs (the mediator's
/// authorization pipe); what it decides itself is about the data: which user may hold a new key, and whether a key belongs to the user named.
/// </summary>
public interface IApiKeyManagementService : IScopedDependency
{
    Task<PagedResult<ApiKeySummaryDto>> ListForUserAsync(int userId, PagedRequest page, CancellationToken ct = default);

    /// <summary>Creates a key for <paramref name="userId"/>: the caller themselves, or a service account. Never a system user or another person.</summary>
    Task<CreateUserApiKeyResponseData> CreateForUserAsync(int callerId, int userId, CreateUserApiKeyCommand command, CancellationToken ct = default);

    /// <summary>The legacy self-service create: a key for the caller, unless the caller is a system user (e.g. authenticated by an install bootstrap key).</summary>
    Task<CreateApiKeyResponseData> CreateForCallerAsync(int callerId, CreateApiKeyCommand command, CancellationToken ct = default);

    /// <summary>Revokes key <paramref name="apiKeyId"/> of <paramref name="userId"/> through the same path as every other revocation, so both cache entries are evicted.</summary>
    Task RevokeForUserAsync(int userId, int apiKeyId, CancellationToken ct = default);

    Task<PagedResult<ApiKeySummaryDto>> ListAllAsync(ListApiKeysRequest request, CancellationToken ct = default);
}

public class ApiKeyManagementService : IApiKeyManagementService
{
    private readonly IRepository _repository;
    private readonly IAccountService _accountService;
    private readonly ICallerOriginAccessor _callerOrigin;

    public ApiKeyManagementService(IRepository repository, IAccountService accountService, ICallerOriginAccessor callerOrigin)
    {
        _repository = repository;
        _accountService = accountService;
        _callerOrigin = callerOrigin;
    }

    public async Task<PagedResult<ApiKeySummaryDto>> ListForUserAsync(int userId, PagedRequest page, CancellationToken ct = default)
    {
        await LoadOwnerAsync(userId, ct).ConfigureAwait(false);

        return await PageAsync(_repository.QueryNoTracking<UserAccountApiKey>(k => k.UserAccountId == userId && !k.IsDisabled), DateTimeOffset.UtcNow, page, ct).ConfigureAwait(false);
    }

    public async Task<CreateUserApiKeyResponseData> CreateForUserAsync(int callerId, int userId, CreateUserApiKeyCommand command, CancellationToken ct = default)
    {
        var owner = await LoadOwnerAsync(userId, ct).ConfigureAwait(false);

        EnsureMayHoldKeyFrom(owner, callerId);

        var created = await _accountService.CreateApiKeyAsync(owner.Id, ToCreateApiKeyCommand(command), KindFor(command.Kind), ct).ConfigureAwait(false);
        var summary = await Summaries(_repository.QueryNoTracking<UserAccountApiKey>(k => k.Id == created.Id), DateTimeOffset.UtcNow).SingleAsync(ct).ConfigureAwait(false);

        return ToCreated(summary, created.ApiKey);
    }

    public async Task<CreateApiKeyResponseData> CreateForCallerAsync(int callerId, CreateApiKeyCommand command, CancellationToken ct = default)
    {
        var owner = await LoadOwnerAsync(callerId, ct).ConfigureAwait(false);

        EnsureMayHoldKeyFrom(owner, callerId);

        return await _accountService.CreateApiKeyAsync(owner.Id, command, KindFor(null), ct).ConfigureAwait(false);
    }

    public async Task RevokeForUserAsync(int userId, int apiKeyId, CancellationToken ct = default)
    {
        var key = await LoadOwnedKeyAsync(userId, apiKeyId, ct).ConfigureAwait(false);

        EnsureNotBootstrap(key);

        await _accountService.DeleteApiKeyAsync(key.Id, userId, ct).ConfigureAwait(false);
    }

    public Task<PagedResult<ApiKeySummaryDto>> ListAllAsync(ListApiKeysRequest request, CancellationToken ct = default)
    {
        var now = DateTimeOffset.UtcNow;

        return PageAsync(FilteredKeys(request, now), now, request, ct);
    }

    private async Task<PagedResult<ApiKeySummaryDto>> PageAsync(IQueryable<UserAccountApiKey> keys, DateTimeOffset now, PagedRequest page, CancellationToken ct)
    {
        var summaries = Summaries(keys, now).OrderByDescending(s => s.CreatedDate).ThenByDescending(s => s.Id);

        var totalCount = await summaries.CountAsync(ct).ConfigureAwait(false);
        var items = await summaries.Skip(page.Skip).Take(page.Take).ToListAsync(ct).ConfigureAwait(false);

        return new PagedResult<ApiKeySummaryDto> { Items = items, TotalCount = totalCount };
    }

    // ── One user's keys ──────────────────────────────────────────────────────

    private async Task<UserAccount> LoadOwnerAsync(int userId, CancellationToken ct) =>
        await _repository.QueryNoTracking<UserAccount>(u => u.Id == userId).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? throw new ApiKeyOwnerNotFoundException(userId);

    private async Task<UserAccountApiKey> LoadOwnedKeyAsync(int userId, int apiKeyId, CancellationToken ct) =>
        await _repository.QueryNoTracking<UserAccountApiKey>(k => k.Id == apiKeyId && k.UserAccountId == userId && !k.IsDisabled).FirstOrDefaultAsync(ct).ConfigureAwait(false) ?? throw new ApiKeyNotFoundException(userId, apiKeyId);

    private static void EnsureMayHoldKeyFrom(UserAccount owner, int callerId)
    {
        if (owner.IsSystem)
            throw new ApiKeyForSystemUserException(owner.Id);

        if (owner.Id != callerId && !owner.IsService)
            throw new ApiKeyForAnotherPersonException(owner.Id);
    }

    private static void EnsureNotBootstrap(UserAccountApiKey key)
    {
        if (key.Kind == ApiKeyKind.Bootstrap)
            throw new BootstrapApiKeyNotRevocableException(key.Id);
    }

    /// <summary>An AI agent can only ever mint AI-agent keys: otherwise it could create itself an ordinary key and stop being recognised as an agent.</summary>
    private ApiKeyKind KindFor(ApiKeyKind? requested) => _callerOrigin.IsAiAgent ? ApiKeyKind.AiAgent : requested ?? ApiKeyKind.User;

    private static CreateApiKeyCommand ToCreateApiKeyCommand(CreateUserApiKeyCommand command) => new() { Description = command.Purpose, ExpiresAt = command.ExpiresAt, ExpiresInDays = command.ExpiresInDays };

    private static CreateUserApiKeyResponseData ToCreated(ApiKeySummaryDto summary, string rawKey) => new()
    {
        Id = summary.Id,
        OwnerUserId = summary.OwnerUserId,
        OwnerDisplayName = summary.OwnerDisplayName,
        OwnerIsServiceAccount = summary.OwnerIsServiceAccount,
        Purpose = summary.Purpose,
        Hint = summary.Hint,
        Kind = summary.Kind,
        CreatedDate = summary.CreatedDate,
        ExpiresAt = summary.ExpiresAt,
        LastUsedAt = summary.LastUsedAt,
        IsExpired = summary.IsExpired,
        ApiKey = rawKey
    };

    // ── Every key ────────────────────────────────────────────────────────────

    private IQueryable<UserAccountApiKey> FilteredKeys(ListApiKeysRequest request, DateTimeOffset now)
    {
        var keys = _repository.QueryNoTracking<UserAccountApiKey>(k => !k.IsDisabled).Where(ApiKeyStateFilter.For(request.State, request.ExpiringWithinDays, now));

        return OfUser(WithPurpose(keys, request.Purpose), request.UserId);
    }

    private static IQueryable<UserAccountApiKey> WithPurpose(IQueryable<UserAccountApiKey> keys, string purpose)
    {
        if (string.IsNullOrWhiteSpace(purpose)) return keys;

        var lowered = purpose.Trim().ToLowerInvariant();

        return keys.Where(k => k.Description != null && k.Description.ToLower().Contains(lowered));
    }

    private static IQueryable<UserAccountApiKey> OfUser(IQueryable<UserAccountApiKey> keys, int? userId) => userId.HasValue ? keys.Where(k => k.UserAccountId == userId.Value) : keys;

    private IQueryable<ApiKeySummaryDto> Summaries(IQueryable<UserAccountApiKey> keys, DateTimeOffset now) =>
        keys.Join(_repository.QueryNoTracking<UserAccount>(), k => k.UserAccountId, u => u.Id, (k, u) => new ApiKeySummaryDto
        {
            Id = k.Id,
            OwnerUserId = u.Id,
            OwnerDisplayName = u.DisplayName,
            OwnerIsServiceAccount = u.IsService,
            Purpose = k.Description,
            Hint = k.KeyHint,
            Kind = k.Kind,
            CreatedDate = k.CreatedDate,
            ExpiresAt = k.ExpiresAt,
            LastUsedAt = k.LastUsedAt,
            IsExpired = k.ExpiresAt != null && k.ExpiresAt <= now
        });
}
