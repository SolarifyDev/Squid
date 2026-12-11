using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ExternalFeed;

[RequiresPermission(Permission.FeedView)]
[MessageSummary("Test that a package feed can be reached.")]
[ChangeRisk(ChangeRisk.Medium)]
public class TestExternalFeedCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }
    [ResourceScope(ResourceKind.ExternalFeed)]
    public int Id { get; set; }
}

public class TestExternalFeedResponse : SquidResponse<TestExternalFeedResponseData>
{
}

public class TestExternalFeedResponseData
{
    public bool Success { get; set; }
    public string Message { get; set; }
}
