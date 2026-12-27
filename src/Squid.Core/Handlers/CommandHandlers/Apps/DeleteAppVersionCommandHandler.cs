using Squid.Core.Services.Apps;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class DeleteAppVersionCommandHandler(IAppVersionService versions) : ICommandHandler<DeleteAppVersionCommand, DeleteAppVersionResponse>
{
    public async Task<DeleteAppVersionResponse> Handle(IReceiveContext<DeleteAppVersionCommand> context, CancellationToken cancellationToken)
    {
        var data = await versions.DeleteAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DeleteAppVersionResponse { Data = data };
    }
}
