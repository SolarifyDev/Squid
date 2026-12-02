using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.ExternalFeeds.Exceptions;

/// <summary>The feed a request addresses does not exist, or is in another space. The message is the one a feed update has always reported.</summary>
public sealed class ExternalFeedNotFoundException(int feedId) : InvalidOperationException("ExternalFeed not found"), IResourceNotFoundException
{
    public int FeedId { get; } = feedId;
}
