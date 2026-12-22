using Squid.Core.Services.Assistant.Conversations;
using Squid.Message.Commands.Assistant;

namespace Squid.Core.Handlers.CommandHandlers.Assistant;

public class CreateAssistantConversationCommandHandler(IAssistantConversationService conversations) : ICommandHandler<CreateAssistantConversationCommand, CreateAssistantConversationResponse>
{
    public async Task<CreateAssistantConversationResponse> Handle(IReceiveContext<CreateAssistantConversationCommand> context, CancellationToken cancellationToken)
    {
        var conversation = await conversations.CreateAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CreateAssistantConversationResponse { Data = conversation };
    }
}

public class SendAssistantMessageCommandHandler(IAssistantConversationService conversations) : ICommandHandler<SendAssistantMessageCommand, SendAssistantMessageResponse>
{
    public async Task<SendAssistantMessageResponse> Handle(IReceiveContext<SendAssistantMessageCommand> context, CancellationToken cancellationToken)
    {
        var sent = await conversations.SendAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new SendAssistantMessageResponse { Data = sent };
    }
}

public class CancelAssistantRunCommandHandler(IAssistantConversationService conversations) : ICommandHandler<CancelAssistantRunCommand, CancelAssistantRunResponse>
{
    public async Task<CancelAssistantRunResponse> Handle(IReceiveContext<CancelAssistantRunCommand> context, CancellationToken cancellationToken)
    {
        var run = await conversations.CancelAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new CancelAssistantRunResponse { Data = run };
    }
}

public class DeleteAssistantConversationCommandHandler(IAssistantConversationService conversations) : ICommandHandler<DeleteAssistantConversationCommand, DeleteAssistantConversationResponse>
{
    public async Task<DeleteAssistantConversationResponse> Handle(IReceiveContext<DeleteAssistantConversationCommand> context, CancellationToken cancellationToken)
    {
        await conversations.DeleteAsync(context.Message, cancellationToken).ConfigureAwait(false);

        return new DeleteAssistantConversationResponse();
    }
}
