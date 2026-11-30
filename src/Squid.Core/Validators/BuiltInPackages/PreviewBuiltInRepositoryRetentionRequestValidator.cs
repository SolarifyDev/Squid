using FluentValidation;
using Squid.Message.Constants;
using Squid.Message.Requests.BuiltInPackages;

namespace Squid.Core.Validators.BuiltInPackages;

public class PreviewBuiltInRepositoryRetentionRequestValidator : FluentMessageValidator<PreviewBuiltInRepositoryRetentionRequest>
{
    public PreviewBuiltInRepositoryRetentionRequestValidator()
    {
        RuleFor(r => r.Days).InclusiveBetween(BuiltInFeed.MinRetentionDays, BuiltInFeed.MaxRetentionDays);
    }
}
