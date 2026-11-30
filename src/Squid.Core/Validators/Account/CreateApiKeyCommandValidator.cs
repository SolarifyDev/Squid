using FluentValidation;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Message.Commands.Account;

namespace Squid.Core.Validators.Account;

public class CreateApiKeyCommandValidator : FluentMessageValidator<CreateApiKeyCommand>
{
    public CreateApiKeyCommandValidator()
    {
        RuleFor(c => c.ExpiresAt).Null().When(c => c.ExpiresInDays.HasValue).WithMessage("Set either ExpiresAt or ExpiresInDays, not both");
        RuleFor(c => c.ExpiresAt).Must(BeInTheFuture).When(c => c.ExpiresAt.HasValue).WithMessage("ExpiresAt must be in the future");
        RuleFor(c => c.ExpiresInDays).InclusiveBetween(1, ApiKeyExpiry.MaxExpiresInDays).When(c => c.ExpiresInDays.HasValue);
    }

    private static bool BeInTheFuture(DateTimeOffset? expiresAt) => expiresAt > DateTimeOffset.UtcNow;
}
