using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Assistant;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests;
using Squid.Message.Requests.Assistant;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Conversations;

/// <inheritdoc cref="IAssistantConversationService"/>
public sealed class AssistantConversationService(IAssistantConversationStore store, IAssistantModelDataProvider settings, ISpaceAgentPolicyService policies, ISpaceMembershipResolver membership, ICallerOriginAccessor origin, ICurrentUser currentUser, IAssistantRunWake wake) : IAssistantConversationService
{
    /// <summary>The longest message a person may send, in characters.</summary>
    public const int MaxMessageLength = 20000;

    public async Task<AssistantConversationDto> CreateAsync(CreateAssistantConversationCommand command, CancellationToken ct)
    {
        var userId = EnsureInteractiveUser(nameof(CreateAsync));
        var spaceId = command.SpaceId ?? throw new AssistantSpaceRequiredException();

        await EnsureEnabledAsync(ct).ConfigureAwait(false);
        await EnsureSpaceUsableAsync(userId, spaceId, ct).ConfigureAwait(false);

        return await store.CreateAsync(userId, spaceId, command.Title?.Trim(), ct).ConfigureAwait(false);
    }

    public async Task<PagedResult<AssistantConversationDto>> ListAsync(ListAssistantConversationsRequest request, CancellationToken ct) => await store.ListAsync(EnsureUser(), request.SpaceId ?? throw new AssistantSpaceRequiredException(), request.Skip, Math.Clamp(request.Take, 1, PagedRequest.MaxTake), ct).ConfigureAwait(false);

    public async Task<AssistantConversationDetailDto> GetAsync(Guid conversationId, CancellationToken ct)
    {
        var conversation = await FindOwnAsync(conversationId, ct).ConfigureAwait(false);
        var messages = await store.ListMessagesAsync(conversationId, ct).ConfigureAwait(false);
        var active = await store.FindActiveRunAsync(conversationId, ct).ConfigureAwait(false);
        var last = await store.FindLastRunAsync(conversationId, ct).ConfigureAwait(false);

        return new AssistantConversationDetailDto { Id = conversation.Id, SpaceId = conversation.SpaceId, Title = conversation.Title, CreatedDate = conversation.CreatedDate, UpdatedDate = conversation.UpdatedDate, Messages = messages, ActiveRun = active, LastRun = last };
    }

    public async Task<AssistantMessageSentDto> SendAsync(SendAssistantMessageCommand command, CancellationToken ct)
    {
        var userId = EnsureInteractiveUser(nameof(SendAsync));

        EnsureMessageValid(command.Text);
        await EnsureEnabledAsync(ct).ConfigureAwait(false);

        var conversation = await FindOwnAsync(command.ConversationId, ct).ConfigureAwait(false);

        await EnsureSpaceUsableAsync(userId, conversation.SpaceId, ct).ConfigureAwait(false);

        var sent = await store.SendAsync(command.ConversationId, userId, command.Text.Trim(), ct).ConfigureAwait(false);

        wake.Signal();

        return sent;
    }

    public async Task<AssistantRunDto> CancelAsync(CancelAssistantRunCommand command, CancellationToken ct)
    {
        var userId = EnsureInteractiveUser(nameof(CancelAsync));

        await EnsureOwnRunConversationAsync(command.ConversationId, command.RunId, userId, ct).ConfigureAwait(false);

        return await store.CancelAsync(command.ConversationId, command.RunId, userId, ct).ConfigureAwait(false) ?? throw new AssistantRunNotFoundException(command.RunId);
    }

    public async Task DeleteAsync(DeleteAssistantConversationCommand command, CancellationToken ct) => await store.DeleteAsync(command.ConversationId, EnsureUser(), ct).ConfigureAwait(false);

    public async Task<AssistantRunDto> GetRunAsync(Guid conversationId, Guid runId, CancellationToken ct)
    {
        await FindOwnAsync(conversationId, ct).ConfigureAwait(false);

        return await store.FindRunAsync(conversationId, runId, ct).ConfigureAwait(false) ?? throw new AssistantRunNotFoundException(runId);
    }

    // A conversation is read, written and cancelled only while its owner is still a member of its space: losing the space answers as a conversation that was never there.
    private async Task<AssistantConversationDto> FindOwnAsync(Guid conversationId, CancellationToken ct)
    {
        var userId = EnsureUser();
        var conversation = await store.FindAsync(conversationId, userId, ct).ConfigureAwait(false) ?? throw new AssistantConversationNotFoundException(conversationId);

        if (!await membership.IsMemberAsync(userId, conversation.SpaceId, ct).ConfigureAwait(false))
            throw new AssistantConversationNotFoundException(conversationId);

        return conversation;
    }

    private async Task EnsureOwnRunConversationAsync(Guid conversationId, Guid runId, int userId, CancellationToken ct)
    {
        var conversation = await store.FindAsync(conversationId, userId, ct).ConfigureAwait(false);

        if (conversation == null || !await membership.IsMemberAsync(userId, conversation.SpaceId, ct).ConfigureAwait(false))
            throw new AssistantRunNotFoundException(runId);
    }

    private async Task EnsureEnabledAsync(CancellationToken ct)
    {
        var stored = await settings.GetAsync(ct).ConfigureAwait(false);

        if (stored is not { Enabled: true })
            throw new AssistantNotEnabledException();
    }

    private async Task EnsureSpaceUsableAsync(int userId, int spaceId, CancellationToken ct)
    {
        if (!await membership.IsMemberAsync(userId, spaceId, ct).ConfigureAwait(false))
            throw new AssistantSpaceNotAccessibleException(spaceId);

        var policy = await policies.GetAsync(spaceId, ct).ConfigureAwait(false);

        if (policy.AgentAccess == AgentAccess.Disabled)
            throw new AssistantSpaceDisabledException(spaceId);
    }

    private static void EnsureMessageValid(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new AssistantMessageInvalidException("it is empty");

        if (text.Length > MaxMessageLength)
            throw new AssistantMessageInvalidException($"it is longer than {MaxMessageLength} characters");
    }

    private int EnsureInteractiveUser(string operation)
    {
        if (!origin.IsInteractiveSession)
            throw new InteractiveSessionRequiredException(operation);

        return EnsureUser();
    }

    private int EnsureUser() => currentUser.Id ?? throw new InteractiveSessionRequiredException("assistant");
}
