using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Squid.Core.Services.Assistant.Models;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models;

internal static class ModelStreamTestSupport
{
    public static async Task<List<SseEvent>> ReadSseAsync(string transcript)
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(transcript));
        var events = new List<SseEvent>();

        await foreach (var sse in SseReader.ReadAsync(stream, CancellationToken.None)) events.Add(sse);

        return events;
    }

    public static void ShouldBeJson(this string actual, string expected) => JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(expected)).ShouldBeTrue($"expected {expected}\nactual   {actual}");

    public static ModelFinished Finished(this IEnumerable<ModelStreamEvent> events) => events.OfType<ModelFinished>().Single();
}
