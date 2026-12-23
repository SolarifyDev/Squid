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
    private readonly Lazy<IMfaService> _mfaService;
    private readonly IEventService _eventService;
    private readonly TimeProvider _time;

    public AuthenticationSettingsService(
        IRepository repository,
        IUnitOfWork unitOfWork,
        IMfaSecretProtector secretProtector,
        Lazy<IMfaService> mfaService,
        IEventService eventService,
        TimeProvider time = null)
    {
        _repository = repository;
        _unitOfWork = unitOfWork;
        _secretProtector = secretProtector;
        _mfaService = mfaService;
        _eventService = eventService;
        _time = time ?? TimeProvider.System;
    }

    internal AuthenticationSettingsService(
        IRepository repository,
        IUnitOfWork unitOfWork,
        IMfaSecretProtector secretProtector,
        IMfaService mfaService,
        IEventService eventService,
        TimeProvider time = null)
        : this(repository, unitOfWork, secretProtector, new Lazy<IMfaService>(() => mfaService), eventService, time)
    {
    }

    public async Task<TwoFactorPolicySnapshot> GetPolicySnapshotAsync(CancellationToken ct = default)
    {
        var row = await _repository
            .QueryNoTracking<AuthenticationSettings>(s => s.Id == AuthenticationSettings.SingletonId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row == null
            ? TwoFactorPolicySnapshot.Default
            : new TwoFactorPolicySnapshot(row.RequireTwoFactor, row.TwoFactorPolicyVersion, row.TwoFactorEnforcedAt);
    }

    public async Task<AuthenticationSettingsDto> GetAsync(int callerUserId, CancellationToken ct = default)
    {
        var snapshot = await GetPolicySnapshotAsync(ct).ConfigureAwait(false);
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
            RequireTwoFactor = snapshot.RequireTwoFactor,
            TwoFactorPolicyVersion = snapshot.PolicyVersion,
            TwoFactorEnforcedAt = snapshot.EnforcedAt,
            MasterKeyReady = masterKeyReady,
            CallerMfaEnabled = callerMfaEnabled,
            EnrolledUserCount = enrolledUserCount,
            TotalInteractiveUserCount = totalInteractiveUserCount
        };
    }

    public async Task<AuthenticationSettingsDto> UpdateAsync(int callerUserId, UpdateAuthenticationSettingsCommand command, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.RequireTwoFactor)
            _secretProtector.EnsureMasterKeyReady();

        await _mfaService.Value.VerifyActiveFactorForSensitiveActionAsync(callerUserId, command.OperatorTotpCode, ct).ConfigureAwait(false);

        var row = await LoadTrackedOrCreateAsync(ct).ConfigureAwait(false);
        var previousRequireTwoFactor = row.RequireTwoFactor;

        row.RequireTwoFactor = command.RequireTwoFactor;

        if (!previousRequireTwoFactor && command.RequireTwoFactor)
        {
            row.TwoFactorPolicyVersion++;
            row.TwoFactorEnforcedAt = _time.GetUtcNow();
        }

        // RecordAsync stages the audit event in the same unit of work as the policy.
        await _eventService.RecordAsync(new RecordEventRequest
        {
            Category = EventCategory.TwoFactorPolicyChanged,
            SpaceId = 0,
            DocumentId = AuthenticationSettings.SingletonId,
            References = new
            {
                PreviousRequireTwoFactor = previousRequireTwoFactor,
                RequireTwoFactor = row.RequireTwoFactor,
                TwoFactorPolicyVersion = row.TwoFactorPolicyVersion
            }
        }, ct).ConfigureAwait(false);

        await SaveChangesAsync(row, ct).ConfigureAwait(false);

        return await GetAsync(callerUserId, ct).ConfigureAwait(false);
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

    private async Task SaveChangesAsync(AuthenticationSettings row, CancellationToken ct)
    {
        try
        {
            await _unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException ||
            ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation, TableName: "authentication_settings" })
        {
            _repository.Detach(row);

            throw new AuthenticationSettingsConcurrentChangeException();
        }
    }
}
