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
/// Manages the instance-wide interactive authentication policy singleton (<see cref="AuthenticationSettings"/>).
/// Enforces fail-closed preconditions before enabling or disabling two-factor authentication:
/// a strong at-rest encryption master key (when enabling) and live second-factor verification of the
/// acting administrator (for both enabling and disabling).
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

        return new AuthenticationSettingsDto
        {
            RequireTwoFactor = row?.RequireTwoFactor ?? false,
            TwoFactorPolicyVersion = row?.TwoFactorPolicyVersion ?? 0,
            TwoFactorEnforcedAt = row?.TwoFactorEnforcedAt,
            MasterKeyReady = masterKeyReady,
            CallerMfaEnabled = callerMfaEnabled,
            EnrolledUserCount = enrolledUserCount,
            TotalInteractiveUserCount = totalInteractiveUserCount,
            SupportedFactorTypes = _providerRegistry.SupportedFactorTypes.ToList()
        };
    }

    public async Task<AuthenticationSettingsDto> UpdateAsync(int callerUserId, UpdateAuthenticationSettingsCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.RequireTwoFactor)
            _secretProtector.EnsureMasterKeyReady();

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

                if (previousRequireTwoFactor == command.RequireTwoFactor)
                    return;

                row.RequireTwoFactor = command.RequireTwoFactor;

                if (command.RequireTwoFactor)
                {
                    row.TwoFactorPolicyVersion++;
                    row.TwoFactorEnforcedAt = _time.GetUtcNow();
                }
                else
                {
                    row.TwoFactorEnforcedAt = null;
                }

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
                        Changes =
                        [
                            new DocumentFieldChange
                            {
                                Field = nameof(AuthenticationSettingsDto.RequireTwoFactor),
                                OldValue = previousRequireTwoFactor.ToString(),
                                NewValue = row.RequireTwoFactor.ToString()
                            },
                            new DocumentFieldChange
                            {
                                Field = nameof(AuthenticationSettingsDto.TwoFactorPolicyVersion),
                                OldValue = previousPolicyVersion.ToString(),
                                NewValue = row.TwoFactorPolicyVersion.ToString()
                            }
                        ]
                    }
                }, token).ConfigureAwait(false);

                await SaveChangesAsync(token).ConfigureAwait(false);
            },
            ct).ConfigureAwait(false);

        return await GetAsync(callerUserId, ct).ConfigureAwait(false);
    }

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
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, TableName: "authentication_settings" })
        {
            _repository.ClearChangeTracker();

            throw new AuthenticationSettingsConcurrentChangeException();
        }
    }
}
