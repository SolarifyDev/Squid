using Squid.Core.Services.Identity;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Enums;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Handlers.RequestHandlers.ProjectTriggers;

public class GetGitTriggerSourcesRequestHandler(
    IGitTriggerSourceService gitTriggerSourceService, IProjectTriggerAccess access, ICurrentUser currentUser)
    : IRequestHandler<GetGitTriggerSourcesRequest, GetGitTriggerSourcesResponse>
{
    private const int MaxTake = 500;

    public async Task<GetGitTriggerSourcesResponse> Handle(
        IReceiveContext<GetGitTriggerSourcesRequest> context, CancellationToken cancellationToken)
    {
        var request = context.Message;
        var userId = currentUser.IsInternal ? 0 : currentUser.Id.GetValueOrDefault();
        var project = await access.EnsureProjectAsync(userId, request.ProjectId, request.SpaceId,
            Permission.ProjectView, cancellationToken).ConfigureAwait(false);
        var sources = await gitTriggerSourceService
            .ListAsync(project.Id, project.SpaceId, request.Keyword, cancellationToken).ConfigureAwait(false);
        var take = Math.Clamp(request.Take ?? MaxTake, 1, MaxTake);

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
