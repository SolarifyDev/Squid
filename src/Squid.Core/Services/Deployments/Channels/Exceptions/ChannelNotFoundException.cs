using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Channels.Exceptions;

/// <summary>Thrown when a channel does not exist (in the request's space, where the lookup is space-bound). Only canonical routes look a channel up by id.</summary>
public sealed class ChannelNotFoundException(int channelId) : InvalidOperationException($"Channel {channelId} not found"), IResourceNotFoundException
{
    public int ChannelId { get; } = channelId;
}
