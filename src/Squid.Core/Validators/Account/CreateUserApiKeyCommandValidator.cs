using FluentValidation;
using Squid.Message.Commands.Account;
using Squid.Message.Enums.Account;

namespace Squid.Core.Validators.Account;

/// <summary>A key can be created for a person or for an AI agent; install bootstrap keys only come from the install-script generator.</summary>
public class CreateUserApiKeyCommandValidator : FluentMessageValidator<CreateUserApiKeyCommand>
{
    public CreateUserApiKeyCommandValidator()
    {
        RuleFor(c => c.Kind).Must(BeCreatable).WithMessage($"Kind must be {nameof(ApiKeyKind.User)} or {nameof(ApiKeyKind.AiAgent)}");
    }

    private static bool BeCreatable(ApiKeyKind? kind) => kind is null or ApiKeyKind.User or ApiKeyKind.AiAgent;
}
