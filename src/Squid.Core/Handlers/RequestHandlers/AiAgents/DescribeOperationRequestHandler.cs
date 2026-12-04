using Squid.Core.Services.AiAgents.Contract;
using Squid.Message.Requests.AiAgents;

namespace Squid.Core.Handlers.RequestHandlers.AiAgents;

public class DescribeOperationRequestHandler(IAgentOperationService operations) : IRequestHandler<DescribeOperationRequest, DescribeOperationResponse>
{
    public Task<DescribeOperationResponse> Handle(IReceiveContext<DescribeOperationRequest> context, CancellationToken cancellationToken) => Task.FromResult(new DescribeOperationResponse { Data = operations.Describe(context.Message.OperationId) });
}
