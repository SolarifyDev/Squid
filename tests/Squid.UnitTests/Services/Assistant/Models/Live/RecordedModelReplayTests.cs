using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Models.Live;

/// <summary>
/// Replays every <c>Recorded/&lt;format&gt;-&lt;scenario&gt;.sse</c> (saved by the live check with LIVE_MODEL_RECORD_DIR) through the matching parser and asserts the
/// scenario's shape. Scenarios: plain-answer, tool-call, tool-call-turn2, parallel-tool-calls, history, max-tokens. With no recordings it passes trivially.
/// </summary>
public class RecordedModelReplayTests
{
    private static readonly string[] Formats = [OpenAiChatModelClient.KindName, AnthropicModelClient.KindName];

    [Fact]
    public async Task EveryRecording_ParsesToItsScenariosShape()
    {
        foreach (var file in Directory.GetFiles(RecordedDir(), "*.sse"))
        {
            var (format, scenario) = Split(Path.GetFileNameWithoutExtension(file));
            var events = await Replay(format, File.ReadAllBytes(file));

            AssertShape(scenario, events, file);
        }
    }

    private static (string Format, string Scenario) Split(string name)
    {
        var format = Formats.FirstOrDefault(f => name.StartsWith(f + "-", StringComparison.Ordinal));

        format.ShouldNotBeNull($"{name}: file name must start with one of {string.Join(", ", Formats)} followed by -<scenario>");

        return (format, name[(format.Length + 1)..]);
    }

    private static async Task<List<ModelStreamEvent>> Replay(string format, byte[] bytes)
    {
        using var stream = new MemoryStream(bytes);
        var events = new List<ModelStreamEvent>();
        Func<SseEvent, IEnumerable<ModelStreamEvent>> feed;
        Func<IEnumerable<ModelStreamEvent>> end;
        Func<bool> done;

        if (format == OpenAiChatModelClient.KindName)
        {
            var p = new OpenAiChatStreamParser();
            (feed, end, done) = (p.Feed, p.End, () => p.IsDone);
        }
        else
        {
            var p = new AnthropicStreamParser();
            (feed, end, done) = (p.Feed, p.End, () => p.IsDone);
        }

        await foreach (var sse in SseReader.ReadAsync(stream, CancellationToken.None))
        {
            events.AddRange(feed(sse));

            if (done()) break;
        }

        events.AddRange(end());

        return events;
    }

    private static void AssertShape(string scenario, List<ModelStreamEvent> events, string file)
    {
        var finished = events.Finished();
        var calls = events.OfType<ModelToolCallCompleted>().Select(e => e.Call).ToList();
        var because = Path.GetFileName(file);

        switch (scenario)
        {
            case "plain-answer":
                events.OfType<ModelTextDelta>().ShouldNotBeEmpty(because);
                finished.StopReason.ShouldBe(ModelStopReason.EndTurn, because);
                (finished.Usage.InputTokens + finished.Usage.OutputTokens).ShouldBeGreaterThan(0, because);
                break;
            case "tool-call":
                calls.Count.ShouldBe(1, because);
                calls[0].Id.ShouldNotBeNullOrWhiteSpace(because);
                System.Text.Json.JsonDocument.Parse(calls[0].ArgumentsJson).Dispose();
                finished.StopReason.ShouldBe(ModelStopReason.ToolUse, because);
                break;
            case "parallel-tool-calls":
                calls.ShouldNotBeEmpty(because);
                calls.Select(c => c.Id).Distinct().Count().ShouldBe(calls.Count, because);
                calls.ForEach(c => System.Text.Json.JsonDocument.Parse(c.ArgumentsJson).Dispose());
                break;
            case "tool-call-turn2":
            case "history":
                calls.ShouldBeEmpty(because);
                finished.Message.Text.ShouldNotBeNullOrWhiteSpace(because);
                finished.StopReason.ShouldBe(ModelStopReason.EndTurn, because);
                break;
            case "max-tokens":
                finished.StopReason.ShouldBe(ModelStopReason.MaxTokens, because);
                break;
            default:
                throw new Xunit.Sdk.XunitException($"{because}: unknown scenario \"{scenario}\"");
        }
    }

    private static string RecordedDir([CallerFilePath] string thisFile = "") => Path.Combine(Path.GetDirectoryName(thisFile)!, "..", "Recorded");
}
