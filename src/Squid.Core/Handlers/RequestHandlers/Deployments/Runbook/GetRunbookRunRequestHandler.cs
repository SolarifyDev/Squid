using Squid.Core.Services.Deployments.Runbooks;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Requests.Deployments.Runbook;
using Squid.Message.Response;

namespace Squid.Core.Handlers.RequestHandlers.Deployments.Runbook;

public class GetRunbookRunsRequestHandler(IRunbookService runbooks)
    : IRequestHandler<GetRunbookRunsRequest, GetRunbookRunsResponse>
{
    public async Task<GetRunbookRunsResponse> Handle(IReceiveContext<GetRunbookRunsRequest> context, CancellationToken cancellationToken)
    {
        var runs = await runbooks.GetRunsAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new GetRunbookRunsResponse
        {
            Data = new PagedResult<RunbookRunStatusDto>
            {
                Items = runs.Runs,
                TotalCount = runs.Count
            }
        };
    }
}

public class GetRunbookRunRequestHandler(IRunbookRunReadService runs)
    : IRequestHandler<GetRunbookRunRequest, GetRunbookRunResponse>
{
    public async Task<GetRunbookRunResponse> Handle(IReceiveContext<GetRunbookRunRequest> context, CancellationToken cancellationToken) =>
        new() { Data = await runs.GetStatusAsync(context.Message.RunId, cancellationToken, context.Message.SpaceId).ConfigureAwait(false) };
}

public class GetRunbookRunLogsRequestHandler(IRunbookRunReadService runs)
    : IRequestHandler<GetRunbookRunLogsRequest, GetRunbookRunLogsResponse>
{
    public async Task<GetRunbookRunLogsResponse> Handle(IReceiveContext<GetRunbookRunLogsRequest> context, CancellationToken cancellationToken)
    {
        var request = context.Message;
        return new GetRunbookRunLogsResponse
        {
            Data = await runs.GetLogsAsync(request.RunId, request.AfterSequenceNumber, request.Take, cancellationToken, request.SpaceId)
                .ConfigureAwait(false)
        };
    }
}
