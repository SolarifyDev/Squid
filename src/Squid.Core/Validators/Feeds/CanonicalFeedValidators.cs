using FluentValidation;
using Squid.Message.Requests.BuiltInPackages;
using Squid.Message.Requests.Deployments.ExternalFeed;
using Squid.Message.Requests.PackageVersioning;

namespace Squid.Core.Validators.Feeds;

/// <summary>A canonical feed or built-in package read is always about one space: without one it is refused, never widened to all spaces.</summary>
public class ExternalFeedListRequestValidator : FluentMessageValidator<ExternalFeedListRequest>
{
    public ExternalFeedListRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class GetExternalFeedRequestValidator : FluentMessageValidator<GetExternalFeedRequest>
{
    public GetExternalFeedRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class PackageVersionRuleListRequestValidator : FluentMessageValidator<PackageVersionRuleListRequest>
{
    public PackageVersionRuleListRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class BuiltInPackageListRequestValidator : FluentMessageValidator<BuiltInPackageListRequest>
{
    public BuiltInPackageListRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}

public class BuiltInPackageVersionListRequestValidator : FluentMessageValidator<BuiltInPackageVersionListRequest>
{
    public BuiltInPackageVersionListRequestValidator()
    {
        RuleFor(r => r.SpaceId).NotNull();
    }
}
