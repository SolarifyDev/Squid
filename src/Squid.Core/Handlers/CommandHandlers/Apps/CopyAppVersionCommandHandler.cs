using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class CopyAppVersionCommandHandler(IAppVersionCopier copier) : ICommandHandler<CopyAppVersionCommand, CopyAppVersionResponse>
{
    public async Task<CopyAppVersionResponse> Handle(IReceiveContext<CopyAppVersionCommand> context, CancellationToken cancellationToken)
    {
        var version = await copier.CopyAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CopyAppVersionResponse { Data = new CopyAppVersionResponseData { Version = version } };
    }
}
