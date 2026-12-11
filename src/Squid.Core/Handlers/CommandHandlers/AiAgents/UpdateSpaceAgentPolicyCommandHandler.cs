using Squid.Core.Services.AiAgents;
using Squid.Message.Commands.AiAgents;

namespace Squid.Core.Handlers.CommandHandlers.AiAgents;

public class UpdateSpaceAgentPolicyCommandHandler : ICommandHandler<UpdateSpaceAgentPolicyCommand, UpdateSpaceAgentPolicyResponse>
{
    private readonly ISpaceAgentPolicyService _policies;

    public UpdateSpaceAgentPolicyCommandHandler(ISpaceAgentPolicyService policies)
    {
        _policies = policies;
    }

    public async Task<UpdateSpaceAgentPolicyResponse> Handle(IReceiveContext<UpdateSpaceAgentPolicyCommand> context, CancellationToken cancellationToken)
    {
        var policy = await _policies.UpdateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new UpdateSpaceAgentPolicyResponse { Data = policy };
    }
}
