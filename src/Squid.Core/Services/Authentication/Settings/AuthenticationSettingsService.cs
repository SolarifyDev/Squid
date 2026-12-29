using FluentValidation;
using FluentValidation.Results;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Events;
using Squid.Message.Commands.Authentication;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Authentication.Settings;

/// <summary>
/// Manages the instance-wide interactive authentication policy singleton (<see cref="AuthenticationSettings"/>)
/// and per-user two-factor enforcement overrides (<see cref="UserTwoFactorPolicy"/>).
/// Enforces fail-closed preconditions before enabling or updating two-factor authentication:
/// a strong at-rest encryption master key (when enabling global or per-user forced 2FA) and live second-factor
/// verification of the acting administrator (for all policy changes).
/// </summary>
public sealed class AuthenticationSettingsService : IAuthenticationSettingsService
{
    private readonly IRepository _repository;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IMfaSecretProtector _secretProtector;
    private readonly IMfaFactorVerificationService _factorVerification;
    private readonly IEventService _eventService;
    private readonly ITwoFactorFactorProviderRegistry _providerRegistry;
    private readonly TimeProvider _time;

    public AuthenticationSettingsService(
        IRepository repository,
        IUnitOfWork unitOfWork,
        IMfaSecretProtector secretProtector,
        IMfaFactorVerificationService factorVerification,
        IEventService eventService,
        ITwoFactorFactorProviderRegistry providerRegistry,
        TimeProvider time = null)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _secretProtector = secretProtector;
        _factorVerification = factorVerification;
        _eventService = eventService;
        _providerRegistry = providerRegistry ?? throw new ArgumentNullException(nameof(providerRegistry));
        _time = time ?? TimeProvider.System;
    }

    public async Task<AuthenticationSettingsDto> GetAsync(int callerUserId, CancellationToken ct = default)
    {
        var row = await _repository
            .QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        var masterKeyReady = _secretProtector.IsMasterKeyReady();
        var callerMfaEnabled = callerUserId > 0
            && await _repository.AnyAsync<UserAccountMfa>(m => m.UserAccountId == callerUserId && m.EnabledAt != null, ct).ConfigureAwait(false);

        var totalInteractiveUserCount = await _repository
            .QueryNoTracking<UserAccount>(u => !u.IsSystem && !u.IsService && !u.IsDisabled)
            .CountAsync(ct)
            .ConfigureAwait(false);

        var enrolledUserCount = await (
            from user in _repository.QueryNoTracking<UserAccount>(u => !u.IsSystem && !u.IsService && !u.IsDisabled)
            join mfa in _repository.QueryNoTracking<UserAccountMfa>(m => m.EnabledAt != null) on user.Id equals mfa.UserAccountId
            select user.Id
        ).CountAsync(ct).ConfigureAwait(false);

        var userPolicies = await _repository
            .QueryNoTracking<UserTwoFactorPolicy>(_ => true)
            .OrderBy(p => p.UserAccountId)
            .Select(p => new { p.UserAccountId, p.PolicyMode })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var includedUserIds = userPolicies
            .Where(p => string.Equals(p.PolicyMode, TwoFactorPolicyModes.Include, StringComparison.Ordinal))
            .Select(p => p.UserAccountId)
            .ToList();

        var excludedUserIds = userPolicies
            .Where(p => string.Equals(p.PolicyMode, TwoFactorPolicyModes.Exclude, StringComparison.Ordinal))
            .Select(p => p.UserAccountId)
            .ToList();

        return new AuthenticationSettingsDto
        {
            RequireTwoFactor = row?.RequireTwoFactor ?? false,
            TwoFactorPolicyVersion = row?.TwoFactorPolicyVersion ?? 0,
            TwoFactorEnforcedAt = row?.TwoFactorEnforcedAt,
            MasterKeyReady = masterKeyReady,
            CallerMfaEnabled = callerMfaEnabled,
            EnrolledUserCount = enrolledUserCount,
            TotalInteractiveUserCount = totalInteractiveUserCount,
            SupportedFactorTypes = _providerRegistry.SupportedFactorTypes.ToList(),
            IncludedUserIds = includedUserIds,
            ExcludedUserIds = excludedUserIds
        };
    }

    public async Task<AuthenticationSettingsDto> UpdateAsync(int callerUserId, UpdateAuthenticationSettingsCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.ExpectedPolicyVersion.HasValue && command.ExpectedPolicyVersion.Value < 0)
            throw new ValidationException([new ValidationFailure(nameof(UpdateAuthenticationSettingsCommand.ExpectedPolicyVersion), "Expected policy version must be non-negative")]);

        var requestedIncluded = NormalizeUserIds(command.IncludedUserIds, nameof(UpdateAuthenticationSettingsCommand.IncludedUserIds));
        var requestedExcluded = NormalizeUserIds(command.ExcludedUserIds, nameof(UpdateAuthenticationSettingsCommand.ExcludedUserIds));
        var updatesUserPolicies = requestedIncluded != null || requestedExcluded != null;

        if (requestedIncluded != null && requestedExcluded != null)
            EnsureNoOverlap(requestedIncluded, requestedExcluded);

        if (command.RequireTwoFactor || requestedIncluded is { Count: > 0 })
            _secretProtector.EnsureMasterKeyReady();

        // Fail fast on a stale policy version before consuming the operator's verification code.
        if (command.ExpectedPolicyVersion.HasValue)
        {
            var currentVersion = await _repository
                .QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId)
                .Select(s => (long?)s.TwoFactorPolicyVersion)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false) ?? 0L;

            if (currentVersion != command.ExpectedPolicyVersion.Value)
                throw new AuthenticationSettingsConcurrentChangeException();
        }

        // Validate user policy inputs before consuming the operator's verification code so bad user IDs
        // or overlap with an omitted list fail fast without burning a TOTP timestep.
        if (updatesUserPolicies)
        {
            await ValidateRequestedPolicyUsersAsync(requestedIncluded, requestedExcluded, ct).ConfigureAwait(false);

            if (requestedIncluded == null || requestedExcluded == null)
            {
                var currentPolicies = await _repository
                    .QueryNoTracking<UserTwoFactorPolicy>(_ => true)
                    .Select(p => new { p.UserAccountId, p.PolicyMode })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);

                var effectiveIncludedPreview = requestedIncluded ?? ExtractUserIds(currentPolicies.Select(p => (p.UserAccountId, p.PolicyMode)), TwoFactorPolicyModes.Include);
                var effectiveExcludedPreview = requestedExcluded ?? ExtractUserIds(currentPolicies.Select(p => (p.UserAccountId, p.PolicyMode)), TwoFactorPolicyModes.Exclude);

                EnsureNoOverlap(effectiveIncludedPreview, effectiveExcludedPreview);
            }
        }

        await _factorVerification.ExecuteWithVerifiedActiveFactorAsync(
            callerUserId,
            command.OperatorVerificationCode,
            async token =>
            {
                await AcquirePolicyWriteLockAsync(token).ConfigureAwait(false);

                var row = await LoadTrackedOrCreateAsync(token).ConfigureAwait(false);
                var previousRequireTwoFactor = row.RequireTwoFactor;
                var previousPolicyVersion = row.TwoFactorPolicyVersion;

                if (command.ExpectedPolicyVersion.HasValue && previousPolicyVersion != command.ExpectedPolicyVersion.Value)
                    throw new AuthenticationSettingsConcurrentChangeException();

                List<UserTwoFactorPolicy> existingPolicies = null;
                List<int> previousIncluded = null;
                List<int> previousExcluded = null;
                List<int> effectiveIncluded = null;
                List<int> effectiveExcluded = null;
                var includedChanged = false;
                var excludedChanged = false;

                if (updatesUserPolicies)
                {
                    existingPolicies = await _repository
                        .Query<UserTwoFactorPolicy>(_ => true)
                        .ToListAsync(token)
                        .ConfigureAwait(false);

                    previousIncluded = ExtractUserIds(existingPolicies.Select(p => (p.UserAccountId, p.PolicyMode)), TwoFactorPolicyModes.Include);
                    previousExcluded = ExtractUserIds(existingPolicies.Select(p => (p.UserAccountId, p.PolicyMode)), TwoFactorPolicyModes.Exclude);

                    effectiveIncluded = requestedIncluded ?? previousIncluded;
                    effectiveExcluded = requestedExcluded ?? previousExcluded;

                    EnsureNoOverlap(effectiveIncluded, effectiveExcluded);
                    await ValidateRequestedPolicyUsersAsync(requestedIncluded, requestedExcluded, token).ConfigureAwait(false);

                    includedChanged = !previousIncluded.SequenceEqual(effectiveIncluded);
                    excludedChanged = !previousExcluded.SequenceEqual(effectiveExcluded);
                }

                var globalChanged = previousRequireTwoFactor != command.RequireTwoFactor;

                if (!globalChanged && !includedChanged && !excludedChanged)
                    return;

                if (globalChanged)
                {
                    row.RequireTwoFactor = command.RequireTwoFactor;
                    row.TwoFactorEnforcedAt = command.RequireTwoFactor ? _time.GetUtcNow() : null;
                }

                if (globalChanged || includedChanged || excludedChanged)
                    row.TwoFactorPolicyVersion++;

                if (includedChanged || excludedChanged)
                    await ApplyUserPolicyDiffAsync(existingPolicies!, effectiveIncluded!, effectiveExcluded!, token).ConfigureAwait(false);

                var changes = BuildAuditChanges(
                    globalChanged,
                    previousRequireTwoFactor,
                    row.RequireTwoFactor,
                    previousPolicyVersion,
                    row.TwoFactorPolicyVersion,
                    includedChanged,
                    previousIncluded,
                    effectiveIncluded,
                    excludedChanged,
                    previousExcluded,
                    effectiveExcluded);

                // RecordAsync stages the audit event in the same unit of work as the policy.
                await _eventService.RecordAsync(new RecordEventRequest
                {
                    Category = EventCategory.TwoFactorPolicyChanged,
                    SpaceId = 0,
                    DocumentId = AuthenticationSettings.SingletonId,
                    References = new DocumentEventReferences
                    {
                        DocumentType = nameof(AuthenticationSettings),
                        DocumentId = AuthenticationSettings.SingletonId,
                        Changes = changes
                    }
                }, token).ConfigureAwait(false);

                await SaveChangesAsync(token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        return await GetAsync(callerUserId, ct).ConfigureAwait(false);
    }

    private static List<int> NormalizeUserIds(List<int> rawUserIds, string propertyName)
    {
        if (rawUserIds == null)
            return null;

        if (rawUserIds.Any(id => id <= 0))
            throw new ValidationException([new ValidationFailure(propertyName, "User IDs must be positive integers")]);

        return rawUserIds.Distinct().OrderBy(id => id).ToList();
    }

    private static void EnsureNoOverlap(List<int> includedUserIds, List<int> excludedUserIds)
    {
        if (includedUserIds.Count == 0 || excludedUserIds.Count == 0)
            return;

        var excludedSet = new HashSet<int>(excludedUserIds);
        var overlapping = includedUserIds.Where(excludedSet.Contains).ToList();

        if (overlapping.Count > 0)
        {
            throw new ValidationException(
            [
                new ValidationFailure(
                    nameof(UpdateAuthenticationSettingsCommand.IncludedUserIds),
                    $"Users cannot be in both IncludedUserIds and ExcludedUserIds: {string.Join(", ", overlapping)}")
            ]);
        }
    }

    private async Task ValidateRequestedPolicyUsersAsync(List<int> requestedIncluded, List<int> requestedExcluded, CancellationToken ct)
    {
        var requestedIds = new HashSet<int>();
        if (requestedIncluded != null)
            requestedIds.UnionWith(requestedIncluded);
        if (requestedExcluded != null)
            requestedIds.UnionWith(requestedExcluded);

        if (requestedIds.Count == 0)
            return;

        var idArray = requestedIds.OrderBy(id => id).ToArray();
        var users = await _repository
            .QueryNoTracking<UserAccount>(u => idArray.Contains(u.Id))
            .Select(u => new { u.Id, u.IsSystem, u.IsService })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var foundById = users.ToDictionary(u => u.Id);
        var missingIncluded = requestedIncluded?.Where(id => !foundById.ContainsKey(id)).ToList() ?? [];
        var missingExcluded = requestedExcluded?.Where(id => !foundById.ContainsKey(id)).ToList() ?? [];

        if (missingIncluded.Count > 0 || missingExcluded.Count > 0)
        {
            var failures = new List<ValidationFailure>();
            if (missingIncluded.Count > 0)
                failures.Add(new ValidationFailure(nameof(UpdateAuthenticationSettingsCommand.IncludedUserIds), $"Unknown user IDs: {string.Join(", ", missingIncluded)}"));
            if (missingExcluded.Count > 0)
                failures.Add(new ValidationFailure(nameof(UpdateAuthenticationSettingsCommand.ExcludedUserIds), $"Unknown user IDs: {string.Join(", ", missingExcluded)}"));

            throw new ValidationException(failures);
        }

        if (users.Any(u => u.IsSystem || u.IsService))
            throw new MfaNotSupportedForAccountException();
    }

    private static List<int> ExtractUserIds(IEnumerable<(int UserAccountId, string PolicyMode)> policies, string mode) =>
        policies
            .Where(p => string.Equals(p.PolicyMode, mode, StringComparison.Ordinal))
            .Select(p => p.UserAccountId)
            .OrderBy(id => id)
            .ToList();

    private async Task ApplyUserPolicyDiffAsync(
        List<UserTwoFactorPolicy> existingPolicies,
        List<int> effectiveIncluded,
        List<int> effectiveExcluded,
        CancellationToken ct)
    {
        var desiredModes = new Dictionary<int, string>(effectiveIncluded.Count + effectiveExcluded.Count);
        foreach (var id in effectiveIncluded)
            desiredModes[id] = TwoFactorPolicyModes.Include;
        foreach (var id in effectiveExcluded)
            desiredModes[id] = TwoFactorPolicyModes.Exclude;

        foreach (var existing in existingPolicies)
        {
            if (desiredModes.TryGetValue(existing.UserAccountId, out var desiredMode))
            {
                if (!string.Equals(existing.PolicyMode, desiredMode, StringComparison.Ordinal))
                {
                    existing.PolicyMode = desiredMode;
                    await _repository.UpdateAsync(existing, ct).ConfigureAwait(false);
                }

                desiredModes.Remove(existing.UserAccountId);
            }
            else
            {
                await _repository.DeleteAsync(existing, ct).ConfigureAwait(false);
            }
        }

        foreach (var (userId, mode) in desiredModes.OrderBy(kv => kv.Key))
        {
            await _repository.InsertAsync(new UserTwoFactorPolicy
            {
                UserAccountId = userId,
                PolicyMode = mode
            }, ct).ConfigureAwait(false);
        }
    }

    private static List<DocumentFieldChange> BuildAuditChanges(
        bool globalChanged,
        bool previousRequireTwoFactor,
        bool newRequireTwoFactor,
        long previousPolicyVersion,
        long newPolicyVersion,
        bool includedChanged,
        List<int> previousIncluded,
        List<int> newIncluded,
        bool excludedChanged,
        List<int> previousExcluded,
        List<int> newExcluded)
    {
        var changes = new List<DocumentFieldChange>();

        if (globalChanged)
        {
            changes.Add(new DocumentFieldChange
            {
                Field = nameof(AuthenticationSettingsDto.RequireTwoFactor),
                OldValue = previousRequireTwoFactor.ToString(),
                NewValue = newRequireTwoFactor.ToString()
            });
        }

        changes.Add(new DocumentFieldChange
        {
            Field = nameof(AuthenticationSettingsDto.TwoFactorPolicyVersion),
            OldValue = previousPolicyVersion.ToString(),
            NewValue = newPolicyVersion.ToString()
        });

        if (includedChanged)
        {
            changes.Add(new DocumentFieldChange
            {
                Field = nameof(AuthenticationSettingsDto.IncludedUserIds),
                OldValue = FormatUserIds(previousIncluded),
                NewValue = FormatUserIds(newIncluded)
            });
        }

        if (excludedChanged)
        {
            changes.Add(new DocumentFieldChange
            {
                Field = nameof(AuthenticationSettingsDto.ExcludedUserIds),
                OldValue = FormatUserIds(previousExcluded),
                NewValue = FormatUserIds(newExcluded)
            });
        }

        return changes;
    }

    private static string FormatUserIds(List<int> userIds) =>
        userIds == null || userIds.Count == 0 ? "[]" : $"[{string.Join(",", userIds)}]";

    private async Task AcquirePolicyWriteLockAsync(CancellationToken ct)
    {
        if (_repository.Database == null || !_repository.Database.IsRelational())
            return;

        await _repository.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO authentication_settings (id, require_two_factor, two_factor_policy_version)
            VALUES ({AuthenticationSettings.SingletonId}, false, 0)
            ON CONFLICT (id) DO NOTHING
            """, ct).ConfigureAwait(false);

        await _repository.Database
            .SqlQueryRaw<int>("SELECT id AS \"Value\" FROM authentication_settings WHERE id = {0} FOR UPDATE", AuthenticationSettings.SingletonId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    private async Task<AuthenticationSettings> LoadTrackedOrCreateAsync(CancellationToken ct)
    {
        var row = await _repository
            .Query<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (row != null) return row;

        row = new AuthenticationSettings();

        await _repository.InsertAsync(row, ct).ConfigureAwait(false);

        return row;
    }

    private async Task SaveChangesAsync(CancellationToken ct)
    {
        try
        {
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                TableName: "authentication_settings" or "user_two_factor_policy"
            } ||
            ex.InnerException is PostgresException
            {
                SqlState: PostgresErrorCodes.ForeignKeyViolation,
                TableName: "user_two_factor_policy"
            })
        {
            _repository.ClearChangeTracker();

            throw new AuthenticationSettingsConcurrentChangeException();
        }
    }
}
