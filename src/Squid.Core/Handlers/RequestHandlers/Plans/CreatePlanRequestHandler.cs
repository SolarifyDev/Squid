using Squid.Core.Services.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.Core.Handlers.RequestHandlers.Plans;

public class CreatePlanRequestHandler : IRequestHandler<CreatePlanRequest, CreatePlanResponse>
{
    private readonly IPlanService _planService;

    public CreatePlanRequestHandler(IPlanService planService)
    {
        _planService = planService;
    }

    public async Task<CreatePlanResponse> Handle(IReceiveContext<CreatePlanRequest> context, CancellationToken cancellationToken)
    {
        var plan = await _planService.PreviewAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CreatePlanResponse { Data = plan };
    }
}
