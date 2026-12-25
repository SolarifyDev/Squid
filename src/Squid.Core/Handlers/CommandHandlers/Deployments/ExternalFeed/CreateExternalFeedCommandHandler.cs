using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.ResourceTypes;
using Squid.Message.Commands.Deployments.ExternalFeed;

namespace Squid.Core.Handlers.CommandHandlers.Deployments.ExternalFeed;

public class CreateExternalFeedCommandHandler : ICommandHandler<CreateExternalFeedCommand, CreateExternalFeedResponse>
{
    private readonly IExternalFeedService _externalFeedService;
    private readonly IResourceTypeService _resourceTypes;

    public CreateExternalFeedCommandHandler(IExternalFeedService externalFeedService, IResourceTypeService resourceTypes)
    {
        _externalFeedService = externalFeedService;
        _resourceTypes = resourceTypes;
    }

    public async Task<CreateExternalFeedResponse> Handle(IReceiveContext<CreateExternalFeedCommand> context, CancellationToken cancellationToken)
    {
        var warnings = await _resourceTypes.PrepareForSaveAsync(context.Message, cancellationToken).ConfigureAwait(false);

        var @event = await _externalFeedService.CreateExternalFeedAsync(context.Message, cancellationToken).ConfigureAwait(false);

        await context.PublishAsync(@event, cancellationToken).ConfigureAwait(false);

        return new CreateExternalFeedResponse
        {
            Warnings = warnings,
            Data = new CreateExternalFeedResponseData
            {
                ExternalFeed = @event.Data
            }
        };
    }
}
