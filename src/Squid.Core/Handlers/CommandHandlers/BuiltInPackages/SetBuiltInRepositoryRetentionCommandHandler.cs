using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Message.Commands.BuiltInPackages;

namespace Squid.Core.Handlers.CommandHandlers.BuiltInPackages;

public class SetBuiltInRepositoryRetentionCommandHandler(IBuiltInRetentionService retention) : ICommandHandler<SetBuiltInRepositoryRetentionCommand, SetBuiltInRepositoryRetentionResponse>
{
    public async Task<SetBuiltInRepositoryRetentionResponse> Handle(IReceiveContext<SetBuiltInRepositoryRetentionCommand> context, CancellationToken cancellationToken)
    {
        var data = await retention.SetAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new SetBuiltInRepositoryRetentionResponse { Data = data };
    }
}
