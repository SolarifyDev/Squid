using System.Text.Json;
using Squid.Message.Models.LiveEvents;

namespace Squid.Core.Services.LiveEvents;

/// <summary>One event of a followed piece of work. Its JSON is written once and shared by everyone who follows the work.</summary>
/// <param name="Cursor">The number of the last line a reader has been sent once it has this event; null when the work has no line yet.</param>
public sealed record LiveEvent(string Name, long? Cursor, ReadOnlyMemory<byte> Data)
{
    /// <summary>The stream closes before the work is done, for one of <see cref="LiveEndReasons"/>. It leaves the reader's cursor as it is.</summary>
    public static LiveEvent Ended(string reason) => new(LiveEventNames.Ended, null, JsonSerializer.SerializeToUtf8Bytes(new { reason }));
}
