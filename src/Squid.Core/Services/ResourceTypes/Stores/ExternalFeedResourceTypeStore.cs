using System.Text.Json.Nodes;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.ResourceTypes.Catalogs;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Constants;

namespace Squid.Core.Services.ResourceTypes.Stores;

/// <summary>
/// A stored feed as a feed edit names it: its type and its properties. The feed data provider (and the at-rest protector it takes) is built only
/// when an edit is actually checked, so a server without a master key still sends feed and account writes (an Octopus import's) through here.
/// </summary>
public sealed class ExternalFeedResourceTypeStore(Lazy<IExternalFeedDataProvider> feeds) : IResourceTypeStore
{
    public Type EditType => typeof(UpdateExternalFeedCommand);

    public async Task<JsonObject> StoredBodyAsync(object edit, CancellationToken ct)
    {
        var stored = (await feeds.Value.GetExternalFeedsByIdsAsync([((UpdateExternalFeedCommand)edit).Id], ct).ConfigureAwait(false)).FirstOrDefault();

        if (stored == null) return null;

        var properties = new JsonObject(ExternalFeedProperties.ParseAll(stored).Select(p => KeyValuePair.Create(p.Key, (JsonNode)JsonValue.Create(p.Value))));

        return new JsonObject { [ResourceTypeCatalogs.Find(ResourceTypeKinds.Feeds).Discriminator] = stored.FeedType, [FeedTypeCatalog.PropertiesLocation] = properties };
    }
}
