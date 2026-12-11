using Squid.Core.Services.Plans;
using Squid.Message.Commands.Plans;

namespace Squid.Core.Handlers.CommandHandlers.Plans;

public class ApplyPlanCommandHandler : ICommandHandler<ApplyPlanCommand, ApplyPlanResponse>
{
    private readonly IPlanService _planService;

    public ApplyPlanCommandHandler(IPlanService planService)
    {
        _planService = planService;
    }

    public async Task<ApplyPlanResponse> Handle(IReceiveContext<ApplyPlanCommand> context, CancellationToken cancellationToken)
    {
        var result = await _planService.ApplyAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ApplyPlanResponse { Data = result };
    }
}
