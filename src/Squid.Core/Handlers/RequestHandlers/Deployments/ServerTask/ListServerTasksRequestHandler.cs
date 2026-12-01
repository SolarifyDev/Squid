using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.ServerTask;

public class ListServerTasksRequestHandler(IServerTaskService serverTaskService) : IRequestHandler<ListServerTasksRequest, ListServerTasksResponse>
{
    public async Task<ListServerTasksResponse> Handle(IReceiveContext<ListServerTasksRequest> context, CancellationToken cancellationToken)
    {
        return new ListServerTasksResponse { Data = await serverTaskService.ListTasksAsync(context.Message, cancellationToken).ConfigureAwait(false) };
    }
}

public class GetServerTaskSummaryRequestHandler(IServerTaskService serverTaskService) : IRequestHandler<GetServerTaskSummaryRequest, GetServerTaskSummaryResponse>
{
    public async Task<GetServerTaskSummaryResponse> Handle(IReceiveContext<GetServerTaskSummaryRequest> context, CancellationToken cancellationToken)
    {
        return new GetServerTaskSummaryResponse { Data = await serverTaskService.GetExistingTaskAsync(context.Message.TaskId, cancellationToken).ConfigureAwait(false) };
    }
}
