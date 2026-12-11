using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public class GetGitTriggerSourcesRequestHandler(IGitTriggerSourceService gitTriggerSourceService)
    : IRequestHandler<GetGitTriggerSourcesRequest, GetGitTriggerSourcesResponse>
{
    private const int MaxTake = 500;

    public async Task<GetGitTriggerSourcesResponse> Handle(
        IReceiveContext<GetGitTriggerSourcesRequest> context, CancellationToken cancellationToken)
    {
        var sources = await gitTriggerSourceService
            .ListAsync(context.Message.ProjectId, context.Message.Keyword, cancellationToken).ConfigureAwait(false);
        var take = Math.Clamp(context.Message.Take ?? MaxTake, 1, MaxTake);

        return new GetGitTriggerSourcesResponse
        {
            Data = new GetGitTriggerSourcesResponseData
            {
                Items = sources.Take(take).ToList(),
                TotalCount = sources.Count
            }
        };
    }
}
