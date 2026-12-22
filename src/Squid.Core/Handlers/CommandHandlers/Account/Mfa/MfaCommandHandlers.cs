using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;

namespace Squid.Core.Handlers.CommandHandlers.Account.Mfa;

public class CompletePasswordChangeChallengeCommandHandler(IMfaService mfaService)
    : ICommandHandler<CompletePasswordChangeChallengeCommand, CompletePasswordChangeChallengeResponse>
{
    public async Task<CompletePasswordChangeChallengeResponse> Handle(IReceiveContext<CompletePasswordChangeChallengeCommand> context, CancellationToken cancellationToken)
    {
        var data = await mfaService.CompletePasswordChangeChallengeAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CompletePasswordChangeChallengeResponse { Data = data };
    }
}

public class StartMfaEnrollmentCommandHandler(IMfaService mfaService)
    : ICommandHandler<StartMfaEnrollmentCommand, StartMfaEnrollmentResponse>
{
    public async Task<StartMfaEnrollmentResponse> Handle(IReceiveContext<StartMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var data = await mfaService.StartEnrollmentAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new StartMfaEnrollmentResponse { Data = data };
    }
}

public class ConfirmMfaEnrollmentCommandHandler(IMfaService mfaService)
    : ICommandHandler<ConfirmMfaEnrollmentCommand, ConfirmMfaEnrollmentResponse>
{
    public async Task<ConfirmMfaEnrollmentResponse> Handle(IReceiveContext<ConfirmMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var data = await mfaService.ConfirmEnrollmentAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ConfirmMfaEnrollmentResponse { Data = data };
    }
}

public class VerifyMfaChallengeCommandHandler(IMfaService mfaService)
    : ICommandHandler<VerifyMfaChallengeCommand, VerifyMfaChallengeResponse>
{
    public async Task<VerifyMfaChallengeResponse> Handle(IReceiveContext<VerifyMfaChallengeCommand> context, CancellationToken cancellationToken)
    {
        var data = await mfaService.VerifyLoginChallengeAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new VerifyMfaChallengeResponse { Data = data };
    }
}

public class StartSelfMfaEnrollmentCommandHandler(IMfaService mfaService, ICurrentUser currentUser)
    : ICommandHandler<StartSelfMfaEnrollmentCommand, StartSelfMfaEnrollmentResponse>
{
    public async Task<StartSelfMfaEnrollmentResponse> Handle(IReceiveContext<StartSelfMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(StartSelfMfaEnrollmentCommand));
        var data = await mfaService.StartSelfEnrollmentAsync(userId, context.Message.FactorType, cancellationToken).ConfigureAwait(false);

        return new StartSelfMfaEnrollmentResponse { Data = data };
    }
}

public class ConfirmSelfMfaEnrollmentCommandHandler(IMfaService mfaService, ICurrentUser currentUser)
    : ICommandHandler<ConfirmSelfMfaEnrollmentCommand, ConfirmSelfMfaEnrollmentResponse>
{
    public async Task<ConfirmSelfMfaEnrollmentResponse> Handle(IReceiveContext<ConfirmSelfMfaEnrollmentCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(ConfirmSelfMfaEnrollmentCommand));
        var data = await mfaService.ConfirmSelfEnrollmentAsync(userId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ConfirmSelfMfaEnrollmentResponse { Data = data };
    }
}

public class DisableSelfMfaCommandHandler(IMfaService mfaService, ICurrentUser currentUser)
    : ICommandHandler<DisableSelfMfaCommand, DisableSelfMfaResponse>
{
    public async Task<DisableSelfMfaResponse> Handle(IReceiveContext<DisableSelfMfaCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(DisableSelfMfaCommand));

        await mfaService.DisableSelfAsync(userId, context.Message, cancellationToken).ConfigureAwait(false);

        return new DisableSelfMfaResponse();
    }
}

public class RotateMfaRecoveryCodesCommandHandler(IMfaService mfaService, ICurrentUser currentUser)
    : ICommandHandler<RotateMfaRecoveryCodesCommand, RotateMfaRecoveryCodesResponse>
{
    public async Task<RotateMfaRecoveryCodesResponse> Handle(IReceiveContext<RotateMfaRecoveryCodesCommand> context, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(RotateMfaRecoveryCodesCommand));
        var data = await mfaService.RotateRecoveryCodesAsync(userId, context.Message, cancellationToken).ConfigureAwait(false);

        return new RotateMfaRecoveryCodesResponse { Data = data };
    }
}

public class ResetUserMfaCommandHandler(IMfaService mfaService, ICurrentUser currentUser)
    : ICommandHandler<ResetUserMfaCommand, ResetUserMfaResponse>
{
    public async Task<ResetUserMfaResponse> Handle(IReceiveContext<ResetUserMfaCommand> context, CancellationToken cancellationToken)
    {
        var operatorUserId = currentUser.Id ?? throw new InteractiveSessionRequiredException(nameof(ResetUserMfaCommand));

        await mfaService.ResetUserMfaAsync(operatorUserId, context.Message, cancellationToken).ConfigureAwait(false);

        return new ResetUserMfaResponse();
    }
}

public class PurgeExpiredMfaRecordsCommandHandler(IMfaService mfaService)
    : ICommandHandler<PurgeExpiredMfaRecordsCommand, PurgeExpiredMfaRecordsResponse>
{
    public async Task<PurgeExpiredMfaRecordsResponse> Handle(IReceiveContext<PurgeExpiredMfaRecordsCommand> context, CancellationToken cancellationToken)
    {
        var purged = await mfaService.PurgeExpiredRecordsAsync(cancellationToken).ConfigureAwait(false);

        return new PurgeExpiredMfaRecordsResponse { Data = purged };
    }
}
