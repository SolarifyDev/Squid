using FluentValidation;
using Squid.Message.Requests.Assistant;

namespace Squid.Core.Validators.Assistant;

public class ListAssistantConversationsRequestValidator : FluentMessageValidator<ListAssistantConversationsRequest>
{
    public ListAssistantConversationsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull().GreaterThan(0);
    }
}
