using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Channel;

public class CreateOrUpdateChannelModel
{
    public string Name { get; set; }
    public string Description { get; set; }
    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }
    [ResourceScope(ResourceKind.Lifecycle)]
    public int? LifecycleId { get; set; }
    public int SpaceId { get; set; }
    public string Slug { get; set; }
    public bool IsDefault { get; set; }
}
