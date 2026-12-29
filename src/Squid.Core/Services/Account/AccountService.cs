using Microsoft.AspNetCore.Identity;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Squid.Message.Requests;
using Squid.Message.Requests.Account;
using Squid.Message.Response;

namespace Squid.Core.Services.Account;

public interface IAccountService : IScopedDependency
{
    Task<CreateUserResponseData> CreateUserAsync(CreateUserCommand command, CancellationToken cancellationToken = default);
    Task<LoginResponseData> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default);
    Task<List<UserAccountDto>> GetAllAsync(CancellationToken cancellationToken = default);
    /// <summary>One page of the users <see cref="GetAllAsync"/> lists, in id order.</summary>
    Task<PagedResult<UserAccountDto>> ListAsync(PagedRequest page, CancellationToken cancellationToken = default);
    Task<UserAccountDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default);
    Task<UserAccountDto?> GetByApiKeyAsync(string apiKey, CancellationToken cancellationToken = default);
    /// <summary>Replaces the password and ends every web sign-in made before. The person's own change returns a new one to carry on with; a reset by somebody else returns null.</summary>
    Task<ChangePasswordResponseData?> ChangePasswordAsync(int userId, string? currentPassword, string newPassword, bool isSelf, CancellationToken ct = default);
    /// <summary>Replaces the password and ends every web sign-in made before, preserving verified MFA session claims on the replacement sign-in when the caller changed their own password inside an MFA-verified session.</summary>
    Task<ChangePasswordResponseData?> ChangePasswordAsync(int userId, string? currentPassword, string newPassword, bool isSelf, VerifiedMfaSession verifiedMfa, CancellationToken ct = default);
    /// <summary>Disables or enables an account. Disabling ends its web sign-ins for good; its API keys work again once it is enabled.</summary>
    Task UpdateUserStatusAsync(int userId, bool isDisabled, int currentUserId, CancellationToken ct = default);
    Task<CreateApiKeyResponseData> CreateApiKeyAsync(int userId, string description, CancellationToken ct = default);
    Task<CreateApiKeyResponseData> CreateApiKeyAsync(int userId, CreateApiKeyCommand command, CancellationToken ct = default);
    /// <summary>Creates a key of <paramref name="kind"/>; the internal user's install-script keys are always bootstrap keys, whatever is asked for.</summary>
    Task<CreateApiKeyResponseData> CreateApiKeyAsync(int userId, CreateApiKeyCommand command, ApiKeyKind kind, CancellationToken ct = default);
    /// <summary>Revokes key <paramref name="apiKeyId"/> of <paramref name="currentUserId"/>. Another user's key and a bootstrap key are reported as not found, exactly like an id that does not exist.</summary>
    Task DeleteApiKeyAsync(int apiKeyId, int currentUserId, CancellationToken ct = default);
    Task<List<ApiKeyDto>> GetApiKeysAsync(int userId, CancellationToken ct = default);

    /// <summary>
    /// Finds a single active API key owned by <paramref name="userId"/> whose
    /// <c>Description</c> matches verbatim, returning the raw key value so the caller
    /// can reuse it (used by the install-script generator to reuse the shared
    /// bootstrap key instead of minting a new one on every call). Returns null when
    /// no matching active key exists.
    /// </summary>
    Task<ApiKeyWithSecret?> FindApiKeyByDescriptionAsync(int userId, string description, CancellationToken ct = default);

    /// <summary>
    /// Disables every active API key owned by <paramref name="userId"/> whose
    /// <c>Description</c> matches verbatim. Returns the count disabled. Used by
    /// the bootstrap-key rotation endpoint -- after this returns, the next
    /// <see cref="FindApiKeyByDescriptionAsync"/> with the same description
    /// returns null, forcing a fresh mint on the next install-script generation.
    /// </summary>
    Task<int> DisableApiKeysByDescriptionAsync(int userId, string description, CancellationToken ct = default);
}

/// <summary>
/// Internal-only DTO carrying the raw API key value for trusted Core callers
/// (install-script generator, bootstrap-key rotation). Never expose to controllers /
/// API responses -- the production <see cref="ApiKeyDto"/> with <c>MaskedKey</c>
/// is the operator-facing shape.
/// </summary>
public sealed record ApiKeyWithSecret(int Id, string ApiKey, string Description, DateTimeOffset CreatedDate);

public class AccountService : IAccountService
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IUserTokenService _userTokenService;
    private readonly ITeamDataProvider _teamDataProvider;
    private readonly ICacheManager _cacheManager;
    private readonly IMfaLoginChallengeService _mfaLoginChallengeService;
    private readonly IMfaChallengeStore _challengeStore;
    private readonly IMfaRateLimiter _mfaRateLimiter;
    /// <summary>What a service account stores as its password hash: no password verifies against it, and login refuses service accounts before trying.</summary>
    private const string UnusablePasswordHash = "";

    private readonly PasswordHasher<UserAccount> _passwordHasher = new();

    public AccountService(
        IRepository repository,
        IUnitOfWork unitOfWork,
        IUserTokenService userTokenService,
        ITeamDataProvider teamDataProvider,
        ICacheManager cacheManager,
        IMfaLoginChallengeService mfaLoginChallengeService,
        IMfaChallengeStore challengeStore,
        IMfaRateLimiter mfaRateLimiter = null)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _userTokenService = userTokenService;
        _teamDataProvider = teamDataProvider;
        _cacheManager = cacheManager;
        _mfaLoginChallengeService = mfaLoginChallengeService ?? throw new ArgumentNullException(nameof(mfaLoginChallengeService));
        _challengeStore = challengeStore ?? throw new ArgumentNullException(nameof(challengeStore));
        _mfaRateLimiter = mfaRateLimiter;
    }

    public async Task<CreateUserResponseData> CreateUserAsync(CreateUserCommand command, CancellationToken cancellationToken = default)
    {
        var userName = NormalizeUserNameInput(command.UserName);
        var password = command.Password;

        if (string.IsNullOrWhiteSpace(userName))
            throw new ArgumentException("UserName is required");

        if (!command.IsService) EnsurePasswordAcceptable(password);

        var normalizedUserName = userName.ToUpperInvariant();
        var exists = await _repository.AnyAsync<UserAccount>(x => x.NormalizedUserName == normalizedUserName, cancellationToken).ConfigureAwait(false);

        if (exists)
            throw new ArgumentException($"User '{userName}' already exists");

        var displayName = string.IsNullOrWhiteSpace(command.DisplayName) ? userName : command.DisplayName.Trim();

        var user = new UserAccount
        {
            UserName = userName,
            NormalizedUserName = normalizedUserName,
            DisplayName = displayName,
            IsDisabled = false,
            IsSystem = false,
            IsService = command.IsService,
            CreatedDate = DateTime.UtcNow,
            LastModifiedDate = DateTime.UtcNow
        };

        user.PasswordHash = command.IsService ? UnusablePasswordHash : _passwordHasher.HashPassword(user, password);

        await _repository.InsertAsync(user, cancellationToken).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        await AddToEveryoneTeamAsync(user.Id, cancellationToken).ConfigureAwait(false);

        return new CreateUserResponseData
        {
            IsSucceeded = true,
            UserAccount = ToDto(user)
        };
    }

    public async Task<LoginResponseData> LoginAsync(LoginRequest request, CancellationToken cancellationToken = default)
    {
        var userName = NormalizeUserNameInput(request.UserName);
        var password = request.Password;

        if (string.IsNullOrWhiteSpace(userName) || string.IsNullOrWhiteSpace(password))
            throw new UnauthorizedAccessException("Invalid username or password");

        var user = await _repository.FirstOrDefaultAsync<UserAccount>(
            x => x.NormalizedUserName == userName.ToUpperInvariant(), cancellationToken).ConfigureAwait(false);

        if (user == null || user.IsDisabled || user.IsService || user.IsSystem)
            throw new UnauthorizedAccessException("Invalid username or password");

        var verifyResult = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, password);

        if (verifyResult == PasswordVerificationResult.Failed)
            throw new UnauthorizedAccessException("Invalid username or password");

        if (verifyResult == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = _passwordHasher.HashPassword(user, password);
            user.LastModifiedDate = DateTime.UtcNow;
            await SaveChangeAsync(user, SignInChange.Keep, cancellationToken).ConfigureAwait(false);
        }

        return await _mfaLoginChallengeService.EvaluatePostPasswordLoginAsync(user, cancellationToken).ConfigureAwait(false);
    }

    public async Task<List<UserAccountDto>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        var users = await ListableUsers().ToListAsync(cancellationToken).ConfigureAwait(false);
        var enrolledUserIds = await LoadTwoFactorEnabledUserIdsAsync(users, cancellationToken).ConfigureAwait(false);

        return users.Select(u => ToDto(u, enrolledUserIds.Contains(u.Id))).ToList();
    }

    public async Task<PagedResult<UserAccountDto>> ListAsync(PagedRequest page, CancellationToken cancellationToken = default)
    {
        var users = ListableUsers();

        var totalCount = await users.CountAsync(cancellationToken).ConfigureAwait(false);
        var items = await users.OrderBy(u => u.Id).Skip(page.Skip).Take(page.Take).ToListAsync(cancellationToken).ConfigureAwait(false);
        var enrolledUserIds = await LoadTwoFactorEnabledUserIdsAsync(items, cancellationToken).ConfigureAwait(false);

        return new PagedResult<UserAccountDto> { Items = items.Select(u => ToDto(u, enrolledUserIds.Contains(u.Id))).ToList(), TotalCount = totalCount };
    }

    // The users every user list shows: everyone but the system accounts.
    private IQueryable<UserAccount> ListableUsers() => _repository.Query<UserAccount>(x => !x.IsSystem);

    public async Task<UserAccountDto?> GetByIdAsync(int id, CancellationToken cancellationToken = default)
    {
        var user = await _repository.FirstOrDefaultAsync<UserAccount>(x => x.Id == id, cancellationToken).ConfigureAwait(false);

        if (user == null) return null;

        var twoFactorEnabled = await _repository.AnyAsync<UserAccountMfa>(
            m => m.UserAccountId == user.Id && m.EnabledAt != null,
            cancellationToken).ConfigureAwait(false);

        return ToDto(user, twoFactorEnabled);
    }

    public async Task<UserAccountDto?> GetByApiKeyAsync(string apiKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        var apiKeyEntity = await _repository.FirstOrDefaultAsync(ApiKeyLookup.ActiveByRawKey(apiKey), cancellationToken).ConfigureAwait(false);

        if (apiKeyEntity == null || ApiKeyExpiry.IsExpired(apiKeyEntity.ExpiresAt, DateTimeOffset.UtcNow)) return null;

        return await GetByIdAsync(apiKeyEntity.UserAccountId, cancellationToken).ConfigureAwait(false);
    }

    public Task<ChangePasswordResponseData?> ChangePasswordAsync(int userId, string? currentPassword, string newPassword, bool isSelf, CancellationToken ct = default)
        => ChangePasswordAsync(userId, currentPassword, newPassword, isSelf, verifiedMfa: null, ct);

    public async Task<ChangePasswordResponseData?> ChangePasswordAsync(int userId, string? currentPassword, string newPassword, bool isSelf, VerifiedMfaSession verifiedMfa, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < PasswordPolicy.MinimumLength)
            throw new ArgumentException($"New password must be at least {PasswordPolicy.MinimumLength} characters");

        var user = await _repository.FirstOrDefaultAsync<UserAccount>(x => x.Id == userId, ct).ConfigureAwait(false);

        if (user == null)
            throw new UserNotFoundException(userId);

        if (isSelf)
        {
            var verifyResult = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, currentPassword!);

            if (verifyResult == PasswordVerificationResult.Failed)
                throw new UnauthorizedAccessException("Current password is incorrect");
        }

        user.PasswordHash = _passwordHasher.HashPassword(user, newPassword);
        user.MustChangePassword = !isSelf;
        user.LastModifiedDate = DateTime.UtcNow;

        return await SaveChangeAsync(user, isSelf ? SignInChange.Replace : SignInChange.Revoke, ct, verifiedMfa, resetMfaRateLimit: !isSelf).ConfigureAwait(false);
    }

    private async Task<ChangePasswordResponseData> NewSignInAsync(UserAccount user, VerifiedMfaSession verifiedMfa, CancellationToken ct)
    {
        var preserveMfa = verifiedMfa != null
            && await _repository.AnyAsync<UserAccountMfa>(m => m.UserAccountId == user.Id && m.EnabledAt != null, ct).ConfigureAwait(false);
        var token = preserveMfa
            ? _userTokenService.GenerateMfaToken(user, verifiedMfa)
            : _userTokenService.GenerateToken(user);

        return new ChangePasswordResponseData { AccessToken = token.AccessToken, ExpiresAtUtc = token.ExpiresAtUtc };
    }

    public async Task UpdateUserStatusAsync(int userId, bool isDisabled, int currentUserId, CancellationToken ct = default)
    {
        if (userId == currentUserId)
            throw new InvalidOperationException("Cannot disable your own account");

        var user = await _repository.FirstOrDefaultAsync<UserAccount>(x => x.Id == userId, ct).ConfigureAwait(false);

        if (user == null)
            throw new UserNotFoundException(userId);

        if (user.IsSystem)
            throw new InvalidOperationException("Cannot disable a system user");

        user.IsDisabled = isDisabled;
        user.LastModifiedDate = DateTime.UtcNow;

        await SaveChangeAsync(user, isDisabled ? SignInChange.Revoke : SignInChange.Keep, ct).ConfigureAwait(false);

        if (isDisabled)
            await InvalidateApiKeyCacheForUserAsync(userId, ct).ConfigureAwait(false);
    }

    private enum SignInChange { Keep, Revoke, Replace }

    private async Task<ChangePasswordResponseData?> SaveChangeAsync(UserAccount user, SignInChange signIns, CancellationToken ct, VerifiedMfaSession verifiedMfa = null, bool resetMfaRateLimit = false)
    {
        var endSignIns = signIns != SignInChange.Keep;
        if (endSignIns) user.SignInVersion++;

        try
        {
            // Revocation runs an immediate UPDATE, so it must share the account write's transaction.
            await using var transaction = endSignIns && _repository.Database is { CurrentTransaction: null } database
                ? await database.BeginTransactionAsync(ct).ConfigureAwait(false)
                : null;

            if (endSignIns)
                await MfaServiceSupport.LockUserAccountsAsync(_repository, [user.Id], ct).ConfigureAwait(false);

            await _repository.UpdateAsync(user, ct).ConfigureAwait(false);
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

            if (endSignIns)
                await _challengeStore.RevokeUserChallengesAsync(user.Id, ct).ConfigureAwait(false);

            if (resetMfaRateLimit && _mfaRateLimiter != null)
                await _mfaRateLimiter.ResetAccountAsync(MfaServiceSupport.AccountSubject(user.Id), ct).ConfigureAwait(false);

            // A failed MFA lookup or token issuance must leave the original password and sign-ins intact.
            var replacement = signIns == SignInChange.Replace
                ? await NewSignInAsync(user, verifiedMfa, ct).ConfigureAwait(false)
                : null;

            if (transaction != null)
                await transaction.CommitAsync(ct).ConfigureAwait(false);

            return replacement;
        }
        catch (DbUpdateConcurrencyException)
        {
            _repository.Detach(user);

            throw new UserAccountConcurrentChangeException(user.Id);
        }
        catch
        {
            // A rollback does not restore the account in the change tracker.
            _repository.Detach(user);
            throw;
        }
    }

    public Task<CreateApiKeyResponseData> CreateApiKeyAsync(int userId, string description, CancellationToken ct = default)
    {
        return CreateApiKeyAsync(userId, new CreateApiKeyCommand { Description = description }, ct);
    }

    public Task<CreateApiKeyResponseData> CreateApiKeyAsync(int userId, CreateApiKeyCommand command, CancellationToken ct = default)
    {
        return CreateApiKeyAsync(userId, command, ApiKeyKind.User, ct);
    }

    public async Task<CreateApiKeyResponseData> CreateApiKeyAsync(int userId, CreateApiKeyCommand command, ApiKeyKind kind, CancellationToken ct = default)
    {
        var rawKey = ApiKeyMaterial.Generate();
        var entity = BuildApiKeyEntity(userId, command, ApiKeyKinds.Resolve(userId, command.Description, kind), rawKey);

        await _repository.InsertAsync(entity, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        return new CreateApiKeyResponseData
        {
            Id = entity.Id,
            ApiKey = rawKey,
            Description = command.Description
        };
    }

    public async Task DeleteApiKeyAsync(int apiKeyId, int currentUserId, CancellationToken ct = default)
    {
        var apiKey = await _repository.FirstOrDefaultAsync<UserAccountApiKey>(x => x.Id == apiKeyId && x.UserAccountId == currentUserId && x.Kind != ApiKeyKind.Bootstrap, ct).ConfigureAwait(false);

        if (apiKey == null)
            throw new InvalidOperationException($"API Key {apiKeyId} not found");

        apiKey.IsDisabled = true;
        apiKey.LastModifiedDate = DateTimeOffset.UtcNow;

        await _repository.UpdateAsync(apiKey, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        await EvictApiKeysFromCacheAsync([apiKey], ct).ConfigureAwait(false);
    }

    public async Task<List<ApiKeyDto>> GetApiKeysAsync(int userId, CancellationToken ct = default)
    {
        var keys = await _repository.Query<UserAccountApiKey>(x => x.UserAccountId == userId && !x.IsDisabled)
            .ToListAsync(ct).ConfigureAwait(false);

        return keys.Select(k => ApiKeyProjection.ToDto(k, DateTimeOffset.UtcNow)).ToList();
    }

    public async Task<ApiKeyWithSecret?> FindApiKeyByDescriptionAsync(int userId, string description, CancellationToken ct = default)
    {
        var match = await _repository.FirstOrDefaultAsync<UserAccountApiKey>(
            x => x.UserAccountId == userId && x.Description == description && !x.IsDisabled, ct).ConfigureAwait(false);

        if (match == null) return null;

        return new ApiKeyWithSecret(match.Id, match.ApiKey, match.Description ?? string.Empty, match.CreatedDate);
    }

    public async Task<int> DisableApiKeysByDescriptionAsync(int userId, string description, CancellationToken ct = default)
    {
        var matches = await _repository.ToListAsync<UserAccountApiKey>(
            x => x.UserAccountId == userId && x.Description == description && !x.IsDisabled, ct).ConfigureAwait(false);

        if (matches.Count == 0) return 0;

        foreach (var key in matches)
        {
            key.IsDisabled = true;
            key.LastModifiedDate = DateTimeOffset.UtcNow;
        }

        await _repository.UpdateAllAsync(matches, ct).ConfigureAwait(false);
        await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        await EvictApiKeysFromCacheAsync(matches, ct).ConfigureAwait(false);

        return matches.Count;
    }

    private async Task InvalidateApiKeyCacheForUserAsync(int userId, CancellationToken ct)
    {
        var keys = await _repository.Query<UserAccountApiKey>(x => x.UserAccountId == userId && !x.IsDisabled)
            .ToListAsync(ct).ConfigureAwait(false);

        await EvictApiKeysFromCacheAsync(keys, ct).ConfigureAwait(false);
    }

    // Covers this release's and the previous release's entries; a key revoked by a replica still on the previous release stays in this release's hash entry until its TTL ends.
    private async Task EvictApiKeysFromCacheAsync(IEnumerable<UserAccountApiKey> keys, CancellationToken ct)
    {
        foreach (var cacheKey in keys.SelectMany(ApiKeyCacheKeys.EvictionKeysFor))
            await _cacheManager.RemoveAsync(cacheKey, new RedisCachingSetting(), ct).ConfigureAwait(false);
    }

    private static UserAccountApiKey BuildApiKeyEntity(int userId, CreateApiKeyCommand command, ApiKeyKind kind, string rawKey)
    {
        var now = DateTimeOffset.UtcNow;
        var keyHash = ApiKeyMaterial.Hash(rawKey);

        return new UserAccountApiKey
        {
            UserAccountId = userId,
            ApiKey = ApiKeyMaterial.StoredValue(rawKey, keyHash, kind),
            KeyHash = keyHash,
            KeyHint = ApiKeyMaterial.Hint(rawKey),
            Kind = kind,
            ExpiresAt = ApiKeyExpiry.Resolve(command.ExpiresAt, command.ExpiresInDays, now),
            Description = command.Description,
            IsDisabled = false,
            CreatedDate = now,
            LastModifiedDate = now
        };
    }

    private static void EnsurePasswordAcceptable(string password)
    {
        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("Password is required");

        if (password.Length < PasswordPolicy.MinimumLength)
            throw new ArgumentException($"Password length must be at least {PasswordPolicy.MinimumLength} characters");
    }

    private async Task AddToEveryoneTeamAsync(int userId, CancellationToken ct)
    {
        var teams = await _teamDataProvider.GetAllBySpaceAsync(0, ct).ConfigureAwait(false);
        var everyoneTeam = teams.FirstOrDefault(t => t.Name == "Everyone");

        if (everyoneTeam == null) return;

        await _teamDataProvider.AddMemberAsync(new TeamMember { TeamId = everyoneTeam.Id, UserId = userId }, ct: ct).ConfigureAwait(false);
    }

    private static string NormalizeUserNameInput(string? userName)
    {
        return (userName ?? string.Empty).Trim();
    }

    private async Task<HashSet<int>> LoadTwoFactorEnabledUserIdsAsync(IReadOnlyCollection<UserAccount> users, CancellationToken ct)
    {
        if (users.Count == 0)
            return [];

        var userIds = users.Select(u => u.Id).ToArray();
        var query = _repository.QueryNoTracking<UserAccountMfa>(m => userIds.Contains(m.UserAccountId) && m.EnabledAt != null);
        if (query == null)
            return [];

        var enrolledIds = await query
            .Select(m => m.UserAccountId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return enrolledIds.ToHashSet();
    }

    private static UserAccountDto ToDto(UserAccount user, bool twoFactorEnabled = false)
    {
        return new UserAccountDto
        {
            Id = user.Id,
            UserName = user.UserName,
            DisplayName = user.DisplayName,
            IsSystem = user.IsSystem,
            IsDisabled = user.IsDisabled,
            IsService = user.IsService,
            TwoFactorEnabled = twoFactorEnabled,
            CreatedDate = user.CreatedDate
        };
    }
}
