using Squid.Core.Services.Assistant.Conversations;
using Squid.Message.Requests.Assistant;

namespace Squid.Core.Handlers.RequestHandlers.Assistant;

public class ListAssistantConversationsRequestHandler(IAssistantConversationService conversations) : IRequestHandler<ListAssistantConversationsRequest, ListAssistantConversationsResponse>
{
    public async Task<ListAssistantConversationsResponse> Handle(IReceiveContext<ListAssistantConversationsRequest> context, CancellationToken cancellationToken)
    {
        var page = await conversations.ListAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new ListAssistantConversationsResponse { Data = page };
    }
}

public class GetAssistantConversationRequestHandler(IAssistantConversationService conversations) : IRequestHandler<GetAssistantConversationRequest, GetAssistantConversationResponse>
{
    public async Task<GetAssistantConversationResponse> Handle(IReceiveContext<GetAssistantConversationRequest> context, CancellationToken cancellationToken)
    {
        var conversation = await conversations.GetAsync(context.Message.ConversationId, cancellationToken).ConfigureAwait(false);

        return new GetAssistantConversationResponse { Data = conversation };
    }
}

public class GetAssistantRunRequestHandler(IAssistantConversationService conversations) : IRequestHandler<GetAssistantRunRequest, GetAssistantRunResponse>
{
    public async Task<GetAssistantRunResponse> Handle(IReceiveContext<GetAssistantRunRequest> context, CancellationToken cancellationToken)
    {
        var run = await conversations.GetRunAsync(context.Message.ConversationId, context.Message.RunId, cancellationToken).ConfigureAwait(false);

        return new GetAssistantRunResponse { Data = run };
    }
}
