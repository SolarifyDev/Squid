using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.ResourceTypes;
using Squid.Message.Commands.Deployments.ExternalFeed;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.ExternalFeed;

public class UpdateExternalFeedCommandHandler : ICommandHandler<UpdateExternalFeedCommand, UpdateExternalFeedResponse>
{
    private readonly IExternalFeedService _externalFeedService;
    private readonly IResourceTypeService _resourceTypes;

    public UpdateExternalFeedCommandHandler(IExternalFeedService externalFeedService, IResourceTypeService resourceTypes)
    {
        _externalFeedService = externalFeedService;
        _resourceTypes = resourceTypes;
    }

    public async Task<UpdateExternalFeedResponse> Handle(IReceiveContext<UpdateExternalFeedCommand> context, CancellationToken cancellationToken)
    {
        var warnings = await _resourceTypes.PrepareForSaveAsync(context.Message, cancellationToken).ConfigureAwait(false);

        var @event = await _externalFeedService.UpdateExternalFeedAsync(context.Message, cancellationToken).ConfigureAwait(false);

        await context.PublishAsync(@event, cancellationToken).ConfigureAwait(false);

        return new UpdateExternalFeedResponse
        {
            Warnings = warnings,
            Data = new UpdateExternalFeedResponseData
            {
                ExternalFeed = @event.Data
            }
        };
    }
}
