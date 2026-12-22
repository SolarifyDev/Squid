namespace Squid.Message.Contracts.Tentacle;

/// <summary>
/// CapabilitiesRequest implements <see cref="System.Collections.Generic.IEnumerable{T}"/>
/// over <c>string</c> SOLELY to satisfy Halibut 8.1's
/// <c>ParameterCacheKeys.GenerateCacheKey</c> — which only accepts
/// <c>string</c> / <c>Guid</c> / <c>DateTime</c> / <c>DateTimeOffset</c> /
/// <c>IEnumerable</c>. An empty class threw
/// <c>ArgumentOutOfRangeException</c> on every <c>[CacheResponse]</c>-
/// decorated call (the attribute on
/// <see cref="ICapabilitiesService.GetCapabilities"/> triggers cache-key
/// generation BEFORE the RPC). Pre-fix: every production health check
/// silently failed with "Tentacle connectivity failed: ...cache key..."
/// because <c>Squid.Core.Services.DeploymentExecution.Targets.Tentacle.Transport</c>
/// catches everything as connectivity loss.
///
/// <para><b>Wire-shape preservation</b>: <c>[Newtonsoft.Json.JsonObject]</c>
/// forces serialization as a JSON OBJECT (<c>{}</c>) rather than a JSON
/// ARRAY (<c>[]</c>). Without this attribute, Newtonsoft sees the
/// <see cref="System.Collections.Generic.IEnumerable{T}"/> implementation
/// and serializes as <c>[]</c> — wire-shape-incompatible with old
/// tentacles deserializing as <c>CapabilitiesRequest</c>. The attribute
/// keeps the wire shape identical to the pre-fix empty-class form
/// (<c>{}</c>), so mixed-version deployments stay compatible.</para>
/// </summary>
[Newtonsoft.Json.JsonObject(MemberSerialization = Newtonsoft.Json.MemberSerialization.OptIn)]
public class CapabilitiesRequest : System.Collections.Generic.IEnumerable<string>
{
    private readonly string[] _cacheKeyParts = [];

    public CapabilitiesRequest()
    {
    }

    private CapabilitiesRequest(string cacheKeyPart) => _cacheKeyParts = [cacheKeyPart];

    /// <summary>
    /// A request the agent itself answers. Halibut keeps an answer for 60 seconds under the agent's address and what the request enumerates, so the
    /// same question may get what the agent said before it was replaced. The part that makes this one differ is never sent: it still goes out as <c>{}</c>.
    /// </summary>
    public static CapabilitiesRequest AnsweredByTheAgent() => new(Guid.NewGuid().ToString("N"));

    public System.Collections.Generic.IEnumerator<string> GetEnumerator()
        => ((System.Collections.Generic.IEnumerable<string>)_cacheKeyParts).GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
        => GetEnumerator();
}

public class CapabilitiesResponse
{
    public List<string> SupportedServices { get; set; } = new();

    public string AgentVersion { get; set; } = string.Empty;

    public Dictionary<string, string> Metadata { get; set; } = new();
}
