using FluentValidation;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;

namespace Squid.Core.Validators.BuiltInPackages;

public class SetBuiltInRepositoryRetentionCommandValidator : FluentMessageValidator<SetBuiltInRepositoryRetentionCommand>
{
    public SetBuiltInRepositoryRetentionCommandValidator()
    {
        RuleFor(c => c.Days).NotNull().InclusiveBetween(BuiltInFeed.MinRetentionDays, BuiltInFeed.MaxRetentionDays).When(c => !c.KeepForever);
    }
}
