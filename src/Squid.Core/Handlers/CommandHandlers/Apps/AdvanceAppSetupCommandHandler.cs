using Squid.Core.Services.Apps.Setups;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Handlers.CommandHandlers.Apps;

public class AdvanceAppSetupCommandHandler(IAppSetupRunner runner) : ICommandHandler<AdvanceAppSetupCommand, AdvanceAppSetupResponse>
{
    public async Task<AdvanceAppSetupResponse> Handle(IReceiveContext<AdvanceAppSetupCommand> context, CancellationToken cancellationToken)
    {
        await runner.AdvanceAsync(context.Message.SetupId, cancellationToken).ConfigureAwait(false);

        return new AdvanceAppSetupResponse();
    }
}
