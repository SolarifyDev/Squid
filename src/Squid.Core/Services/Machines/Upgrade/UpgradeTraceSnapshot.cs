using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Squid.Core.Services.Machines.Upgrade;

/// <summary>
/// A point-in-time durable snapshot of a machine's upgrade trace: the
/// structured <see cref="UpgradeStatusPayload"/>, the parsed event
/// <see cref="Events"/> timeline, and the Phase B <see cref="Log"/> text — the
/// exact three pieces the in-memory <see cref="IUpgradeEventTimelineStore"/>
/// holds per machine.
///
/// <para>Persisted as a single JSON blob in <c>machine.last_upgrade_trace_json</c>
/// each time it changed, and hydrated back into the in-memory store at server
/// startup, so a server pod restart no longer erases how the most recent upgrade
/// concluded.</para>
///
/// <para>The wrapper keys (<c>status</c>/<c>events</c>/<c>log</c>) are explicit
/// so the on-disk shape doesn't depend on a serializer naming policy; the nested
/// <see cref="UpgradeStatusPayload"/> / <see cref="UpgradeEvent"/> already pin
/// their own field names via <see cref="JsonPropertyNameAttribute"/>. The shape
/// is pinned by <c>UpgradeTracePersistenceShapeTests</c>.</para>
/// </summary>
public sealed record UpgradeTraceSnapshot
{
    [JsonPropertyName("status")]
    public UpgradeStatusPayload Status { get; init; }

    [JsonPropertyName("events")]
    public IReadOnlyList<UpgradeEvent> Events { get; init; } = Array.Empty<UpgradeEvent>();

    [JsonPropertyName("log")]
    public string Log { get; init; } = string.Empty;

    /// <summary>Whether the machine reported nothing of an upgrade.</summary>
    [JsonIgnore]
    public bool IsEmpty => Status == null && Events is not { Count: > 0 } && string.IsNullOrEmpty(Log);

    /// <summary>
    /// Dedup key for the persister: the same for two probes that heard the same,
    /// another one as soon as a step, the status or the log is new. Not serialised.
    /// </summary>
    [JsonIgnore]
    public string Signature => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this, UpgradeTracePersistence.SerializerOptions)));
}
