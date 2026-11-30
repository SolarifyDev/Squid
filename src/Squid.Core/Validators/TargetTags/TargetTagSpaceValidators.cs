using FluentValidation;
using Squid.Message.Commands.TargetTag;
using Squid.Message.Requests.TargetTag;

namespace Squid.Core.Validators.TargetTags;

/// <summary>A canonical target-tag request is always about one space: without one it is refused, never widened to all spaces.</summary>
public class ListTargetTagsRequestValidator : FluentMessageValidator<ListTargetTagsRequest>
{
    public ListTargetTagsRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class DeleteTargetTagCommandValidator : FluentMessageValidator<DeleteTargetTagCommand>
{
    public DeleteTargetTagCommandValidator()
    {
        RuleFor(c => c.SpaceId).NotNull();
    }
}
