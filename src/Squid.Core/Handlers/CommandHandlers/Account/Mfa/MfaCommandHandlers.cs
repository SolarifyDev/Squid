using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;

namespace Squid.Core.Handlers.CommandHandlers.Account.Mfa;

public class CompletePasswordChangeChallengeCommandHandler(IMfaLoginChallengeService loginChallengeService)
    : ICommandHandler<CompletePasswordChangeChallengeCommand, CompletePasswordChangeChallengeResponse>
{
    public async Task<CompletePasswordChangeChallengeResponse> Handle(IReceiveContext<CompletePasswordChangeChallengeCommand> context, CancellationToken cancellationToken)
    {
        var data = await loginChallengeService.CompletePasswordChangeChallengeAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CompletePasswordChangeChallengeResponse { Data = data };
    }
}

public class StartMfaEnrollmentCommandHandler(IMfaEnrollmentService enrollmentService)
    : ICommandHandler<StartMfaEnrollmentCommand, StartMfaEnrollmentResponse>
{
    public async Task<StartMfaEnrollmentResponse> Handle(IReceiveContext<StartMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var data = await enrollmentService.StartEnrollmentAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new StartMfaEnrollmentResponse { Data = data };
    }
}

public class ConfirmMfaEnrollmentCommandHandler(IMfaEnrollmentService enrollmentService)
    : ICommandHandler<ConfirmMfaEnrollmentCommand, ConfirmMfaEnrollmentResponse>
{
    public async Task<ConfirmMfaEnrollmentResponse> Handle(IReceiveContext<ConfirmMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var data = await enrollmentService.ConfirmEnrollmentAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ConfirmMfaEnrollmentResponse { Data = data };
    }
}

public class VerifyMfaChallengeCommandHandler(IMfaLoginChallengeService loginChallengeService)
    : ICommandHandler<VerifyMfaChallengeCommand, VerifyMfaChallengeResponse>
{
    public async Task<VerifyMfaChallengeResponse> Handle(IReceiveContext<VerifyMfaChallengeCommand> context, CancellationToken cancellationToken)
    {
        var data = await loginChallengeService.VerifyLoginChallengeAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new VerifyMfaChallengeResponse { Data = data };
    }
}

public class StartSelfMfaEnrollmentCommandHandler(IMfaEnrollmentService enrollmentService, ICurrentUser currentUser)
    : ICommandHandler<StartSelfMfaEnrollmentCommand, StartSelfMfaEnrollmentResponse>
{
    public async Task<StartSelfMfaEnrollmentResponse> Handle(IReceiveContext<StartSelfMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(StartSelfMfaEnrollmentCommand));
        var data = await enrollmentService.StartSelfEnrollmentAsync(userId, context.Message.FactorType, cancellationToken).ConfigureAwait(false);

        return new StartSelfMfaEnrollmentResponse { Data = data };
    }
}

public class ConfirmSelfMfaEnrollmentCommandHandler(IMfaEnrollmentService enrollmentService, ICurrentUser currentUser)
    : ICommandHandler<ConfirmSelfMfaEnrollmentCommand, ConfirmSelfMfaEnrollmentResponse>
{
    public async Task<ConfirmSelfMfaEnrollmentResponse> Handle(IReceiveContext<ConfirmSelfMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(ConfirmSelfMfaEnrollmentCommand));
        var data = await enrollmentService.ConfirmSelfEnrollmentAsync(userId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ConfirmSelfMfaEnrollmentResponse { Data = data };
    }
}

public class DisableSelfMfaCommandHandler(IMfaAccountManagementService accountManagementService, ICurrentUser currentUser)
    : ICommandHandler<DisableSelfMfaCommand, DisableSelfMfaResponse>
{
    public async Task<DisableSelfMfaResponse> Handle(IReceiveContext<DisableSelfMfaCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(DisableSelfMfaCommand));

        await accountManagementService.DisableSelfAsync(userId, context.Message, cancellationToken).ConfigureAwait(false);

        return new DisableSelfMfaResponse();
    }
}

public class RotateMfaRecoveryCodesCommandHandler(IMfaAccountManagementService accountManagementService, ICurrentUser currentUser)
    : ICommandHandler<RotateMfaRecoveryCodesCommand, RotateMfaRecoveryCodesResponse>
{
    public async Task<RotateMfaRecoveryCodesResponse> Handle(IReceiveContext<RotateMfaRecoveryCodesCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(RotateMfaRecoveryCodesCommand));
        var data = await accountManagementService.RotateRecoveryCodesAsync(userId, context.Message, cancellationToken).ConfigureAwait(false);

        return new RotateMfaRecoveryCodesResponse { Data = data };
    }
}

public class ResetUserMfaCommandHandler(IMfaAccountManagementService accountManagementService, ICurrentUser currentUser)
    : ICommandHandler<ResetUserMfaCommand, ResetUserMfaResponse>
{
    public async Task<ResetUserMfaResponse> Handle(IReceiveContext<ResetUserMfaCommand> context, CancellationToken cancellationToken)
    {
        var operatorUserId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(ResetUserMfaCommand));

        await accountManagementService.ResetUserMfaAsync(operatorUserId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ResetUserMfaResponse();
    }
}

public class PurgeExpiredMfaRecordsCommandHandler(IMfaAccountManagementService accountManagementService)
    : ICommandHandler<PurgeExpiredMfaRecordsCommand, PurgeExpiredMfaRecordsResponse>
{
    public async Task<PurgeExpiredMfaRecordsResponse> Handle(IReceiveContext<PurgeExpiredMfaRecordsCommand> context, CancellationToken cancellationToken)
    {
        var purged = await accountManagementService.PurgeExpiredRecordsAsync(cancellationToken).ConfigureAwait(false);

        return new PurgeExpiredMfaRecordsResponse { Data = purged };
    }
}
