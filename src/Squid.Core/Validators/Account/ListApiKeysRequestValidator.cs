using FluentValidation;
using Squid.Message.Requests.Account;

namespace Squid.Core.Validators.Account;

public class ListApiKeysRequestValidator : FluentMessageValidator<ListApiKeysRequest>
{
    public ListApiKeysRequestValidator()
    {
        RuleFor(r => r.ExpiringWithinDays).InclusiveBetween(1, ListApiKeysRequest.MaxExpiringWithinDays);
        RuleFor(r => r.State).IsInEnum().When(r => r.State.HasValue);
        RuleFor(r => r.UserId).GreaterThan(0).When(r => r.UserId.HasValue);
    }
}
