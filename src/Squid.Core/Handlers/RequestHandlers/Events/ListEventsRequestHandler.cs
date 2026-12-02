using Squid.Core.Services.Events;
using Squid.Message.Requests.Events;

namespace Squid.Core.Handlers.RequestHandlers.Events;

public sealed class ListEventsRequestHandler(IEventService eventService) : IRequestHandler<ListEventsRequest, ListEventsResponse>
{
    public async Task<ListEventsResponse> Handle(IReceiveContext<ListEventsRequest> context, CancellationToken cancellationToken)
    {
        return new ListEventsResponse { Data = await eventService.ListEventsAsync(context.Message, cancellationToken).ConfigureAwait(false) };
    }
}
