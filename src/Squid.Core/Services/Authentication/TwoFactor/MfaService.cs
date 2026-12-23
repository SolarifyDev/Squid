using Squid.Core.Persistence.Entities.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Models.Account;
using Squid.Message.Requests.Account;

namespace Squid.Core.Services.Authentication.TwoFactor;

/// <summary>
/// Thin facade delegating across the focused MFA login-challenge, enrollment, account-management,
/// and factor-verification services.
/// </summary>
public sealed class MfaService(
    IMfaLoginChallengeService loginChallengeService,
    IMfaEnrollmentService enrollmentService,
    IMfaAccountManagementService accountManagementService,
    IMfaFactorVerificationService factorVerificationService) : IMfaService
{
    public Task<LoginResponseData> EvaluatePostPasswordLoginAsync(UserAccount user, CancellationToken ct = default) =>
        loginChallengeService.EvaluatePostPasswordLoginAsync(user, ct);

    public Task<LoginResponseData> CompletePasswordChangeChallengeAsync(CompletePasswordChangeChallengeCommand command, CancellationToken ct = default) =>
        loginChallengeService.CompletePasswordChangeChallengeAsync(command, ct);

    public Task<MfaEnrollmentSetupDto> StartEnrollmentAsync(StartMfaEnrollmentCommand command, CancellationToken ct = default) =>
        enrollmentService.StartEnrollmentAsync(command, ct);

    public Task<MfaEnrollmentConfirmData> ConfirmEnrollmentAsync(ConfirmMfaEnrollmentCommand command, CancellationToken ct = default) =>
        enrollmentService.ConfirmEnrollmentAsync(command, ct);

    public Task<LoginResponseData> VerifyLoginChallengeAsync(VerifyMfaChallengeCommand command, CancellationToken ct = default) =>
        loginChallengeService.VerifyLoginChallengeAsync(command, ct);

    public Task<MfaStatusDto> GetMyStatusAsync(int userId, CancellationToken ct = default) =>
        accountManagementService.GetMyStatusAsync(userId, ct);

    public Task<MfaEnrollmentSetupDto> StartSelfEnrollmentAsync(int userId, string factorType, CancellationToken ct = default) =>
        enrollmentService.StartSelfEnrollmentAsync(userId, factorType, ct);

    public Task<MfaEnrollmentConfirmData> ConfirmSelfEnrollmentAsync(int userId, ConfirmSelfMfaEnrollmentCommand command, CancellationToken ct = default) =>
        enrollmentService.ConfirmSelfEnrollmentAsync(userId, command, ct);

    public Task DisableSelfAsync(int userId, DisableSelfMfaCommand command, CancellationToken ct = default) =>
        accountManagementService.DisableSelfAsync(userId, command, ct);

    public Task<RotateRecoveryCodesData> RotateRecoveryCodesAsync(int userId, RotateMfaRecoveryCodesCommand command, CancellationToken ct = default) =>
        accountManagementService.RotateRecoveryCodesAsync(userId, command, ct);

    public Task ResetUserMfaAsync(int operatorUserId, ResetUserMfaCommand command, CancellationToken ct = default) =>
        accountManagementService.ResetUserMfaAsync(operatorUserId, command, ct);

    public Task VerifyActiveFactorForSensitiveActionAsync(int userId, string code, CancellationToken ct = default) =>
        factorVerificationService.VerifyActiveFactorForSensitiveActionAsync(userId, code, ct);

    public Task ExecuteWithVerifiedActiveFactorAsync(int userId, string code, Func<CancellationToken, Task> action, CancellationToken ct = default) =>
        factorVerificationService.ExecuteWithVerifiedActiveFactorAsync(userId, code, action, ct);

    public Task<T> ExecuteWithVerifiedActiveFactorAsync<T>(int userId, string code, Func<CancellationToken, Task<T>> action, CancellationToken ct = default) =>
        factorVerificationService.ExecuteWithVerifiedActiveFactorAsync(userId, code, action, ct);

    public Task<int> PurgeExpiredRecordsAsync(CancellationToken ct = default) =>
        accountManagementService.PurgeExpiredRecordsAsync(ct);
}
