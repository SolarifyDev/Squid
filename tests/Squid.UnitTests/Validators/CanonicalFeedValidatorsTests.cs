using Squid.Core.Validators.Feeds;
using Squid.Message.Requests.BuiltInPackages;
using Squid.Message.Requests.Deployments.ExternalFeed;
using Squid.Message.Requests.PackageVersioning;

namespace Squid.UnitTests.Validators;

public class CanonicalFeedValidatorsTests
{
    [Theory]
    [InlineData(null, false)]
    [InlineData(1, true)]
    public void CanonicalFeedAndPackageReads_RequireASpace(int? spaceId, bool valid)
    {
        new ExternalFeedListRequestValidator().Validate(new ExternalFeedListRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new GetExternalFeedRequestValidator().Validate(new GetExternalFeedRequest { SpaceId = spaceId, Id = 5 }).IsValid.ShouldBe(valid);
        new PackageVersionRuleListRequestValidator().Validate(new PackageVersionRuleListRequest { SpaceId = spaceId, FeedId = 5 }).IsValid.ShouldBe(valid);
        new BuiltInPackageListRequestValidator().Validate(new BuiltInPackageListRequest { SpaceId = spaceId }).IsValid.ShouldBe(valid);
        new BuiltInPackageVersionListRequestValidator().Validate(new BuiltInPackageVersionListRequest { SpaceId = spaceId, PackageId = "Acme.Web" }).IsValid.ShouldBe(valid);
    }
}
