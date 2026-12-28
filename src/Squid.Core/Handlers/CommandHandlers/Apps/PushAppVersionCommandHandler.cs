using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class PushAppVersionCommandHandler(IAppVersionService versions) : ICommandHandler<PushAppVersionCommand, PushAppVersionResponse>
{
    public async Task<PushAppVersionResponse> Handle(IReceiveContext<PushAppVersionCommand> context, CancellationToken cancellationToken)
    {
        var data = await versions.PushAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new PushAppVersionResponse { Data = data };
    }
}
