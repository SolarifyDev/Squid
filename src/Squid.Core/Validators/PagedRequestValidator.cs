using FluentValidation;
using Squid.Message.Requests;

namespace Squid.Core.Validators;

/// <summary>Validates the paging of every <see cref="PagedRequest"/>: the message validator applies a validator to its message type and every type derived from it.</summary>
public class PagedRequestValidator : FluentMessageValidator<PagedRequest>
{
    public PagedRequestValidator()
    {
        RuleFor(r => r.Skip).GreaterThanOrEqualTo(0);
        RuleFor(r => r.Take).InclusiveBetween(1, PagedRequest.MaxTake);
    }
}
