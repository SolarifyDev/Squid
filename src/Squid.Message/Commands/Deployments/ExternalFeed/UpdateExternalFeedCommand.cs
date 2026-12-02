using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.ExternalFeed;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.ExternalFeed;

[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
public class UpdateExternalFeedCommand : ICommand, ISpaceScoped
{
    public int Id { get; set; }

    public string FeedType { get; set; }

    public Dictionary<string, string> Properties { get; set; }

    public string FeedUri { get; set; }

    public string Username { get; set; }
    
    public string PasswordNewValue { get; set; }

    public string Name { get; set; }

    public string Slug { get; set; }

    public List<string> PackageAcquisitionLocationOptions { get; set; }

    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;
}

public class UpdateExternalFeedResponse : SquidResponse<UpdateExternalFeedResponseData>
{
}

public class UpdateExternalFeedResponseData
{
    public ExternalFeedDto ExternalFeed { get; set; }
}
