using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Channel;
using Squid.Message.Response;

namespace Squid.Message.Commands.Deployments.Channel;

[RequiresPermission(Permission.ChannelEdit)]
[MessageSummary("Update a channel.")]
[ChangeRisk(ChangeRisk.Medium)]
public class UpdateChannelCommand : ICommand, ISpaceAssignable
{
    /// <summary>
    /// The channel to replace, which only the canonical route's <c>{id}</c> sets: the legacy body has never carried it (its model has no id
    /// and the legacy update adds the posted channel), so it is not read from JSON and the legacy route keeps answering as it always has.
    /// </summary>
    [JsonIgnore]
    [ResourceScope(ResourceKind.Channel)]
    public int? Id { get; set; }

    public CreateOrUpdateChannelModel Channel { get; set; }
    int? ISpaceScoped.SpaceId => Channel?.SpaceId;
    void ISpaceAssignable.AssignSpace(int spaceId) { if (Channel != null) Channel.SpaceId = spaceId; }
}

public class UpdateChannelResponse : SquidResponse<ChannelDto>
{
}