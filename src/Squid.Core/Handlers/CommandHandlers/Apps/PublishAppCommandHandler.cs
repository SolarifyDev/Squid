using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class PublishAppCommandHandler(IAppPublishService apps) : ICommandHandler<PublishAppCommand, PublishAppResponse>
{
    public async Task<PublishAppResponse> Handle(IReceiveContext<PublishAppCommand> context, CancellationToken cancellationToken)
    {
        var data = await apps.PublishAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new PublishAppResponse { Data = data };
    }
}
