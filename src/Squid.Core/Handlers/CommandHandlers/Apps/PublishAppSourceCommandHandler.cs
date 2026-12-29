using Squid.Core.Services.Apps.Sources;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class PublishAppSourceCommandHandler(IAppSourcePublisher sources) : ICommandHandler<PublishAppSourceCommand, PublishAppSourceResponse>
{
    public async Task<PublishAppSourceResponse> Handle(IReceiveContext<PublishAppSourceCommand> context, CancellationToken cancellationToken)
    {
        var data = await sources.PublishAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new PublishAppSourceResponse { Data = data };
    }
}
