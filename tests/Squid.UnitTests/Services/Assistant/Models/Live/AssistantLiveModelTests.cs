using System.Net.Http;
using System.Linq;
using System.Text.Json;
using Moq;
using Squid.Api.Assistant.Runs;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Formats.Anthropic;
using Squid.Core.Services.Assistant.Models.Formats.OpenAiChat;
using Squid.Core.Services.Http;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Xunit.Abstractions;

namespace Squid.UnitTests.Services.Assistant.Models.Live;

/// <summary>
/// Opt-in check of the real model clients against a REAL provider endpoint. Does nothing (passes) unless LIVE_MODEL_API_KEY and LIVE_MODEL_FORMAT
/// are set, so CI and other developers are unaffected. See <see cref="LiveModelSettings"/> for the variables. The key is never printed, logged,
/// recorded or put in an assertion message.
/// Run: dotnet test tests/Squid.UnitTests --filter "Category=AssistantLiveModel"
/// </summary>
[Trait("Category", "AssistantLiveModel")]
public class AssistantLiveModelTests(ITestOutputHelper output)
{
    private static readonly ModelToolDefinition Weather = new("get_weather", "Returns the current weather for a city.", """{"type":"object","properties":{"city":{"type":"string","description":"City name"}},"required":["city"]}""");
    private static readonly ModelToolDefinition Time = new("get_time", "Returns the current local time for a city.", """{"type":"object","properties":{"city":{"type":"string","description":"City name"}},"required":["city"]}""");

    private static readonly string SystemPrompt = AssistantSystemPrompt.For("Default");

    [Fact]
    public async Task PlainAnswer_StreamsTextAndFinishesWithUsage()
    {
        await Live("plain-answer", async run =>
        {
            var events = await run.Send(Request([ModelMessage.FromUser("Reply with a short greeting.")]));
            var finished = events.Finished();

            events.OfType<ModelTextDelta>().Count().ShouldBeGreaterThan(0, "no text deltas streamed");
            finished.StopReason.ShouldBe(ModelStopReason.EndTurn);
            finished.Message.Text.ShouldNotBeNullOrWhiteSpace();
            (finished.Usage.InputTokens + finished.Usage.OutputTokens).ShouldBeGreaterThan(0, "no usage reported");
        });
    }

    [Fact]
    public async Task SingleToolCall_IsParsed_AndTheToolResultGetsATextAnswer()
    {
        await Live("tool-call", async run =>
        {
            var first = await run.Send(Request([ModelMessage.FromUser("What is the weather in Paris right now? Use the tool.")], Weather));
            var call = first.OfType<ModelToolCallCompleted>().Single().Call;

            call.Id.ShouldNotBeNullOrWhiteSpace();
            call.Name.ShouldBe("get_weather");
            HasStringArgument(call, "city").ShouldBeTrue("arguments are not a JSON object with a string \"city\"");
            first.Finished().StopReason.ShouldBe(ModelStopReason.ToolUse);

            var history = new List<ModelMessage> { ModelMessage.FromUser("What is the weather in Paris right now? Use the tool."), first.Finished().Message, ModelMessage.FromToolResult(call.Id, "18C and sunny") };
            var second = await run.Send(Request(history, Weather));

            second.OfType<ModelToolCallCompleted>().ShouldBeEmpty("the model asked for the tool again instead of answering");
            second.Finished().Message.Text.ShouldNotBeNullOrWhiteSpace();
        });
    }

    [Fact]
    public async Task ParallelToolCalls_AreParsedSeparately()
    {
        await Live("parallel-tool-calls", async run =>
        {
            var events = await run.Send(Request([ModelMessage.FromUser("I need the weather AND the local time in Tokyo. Call both tools now, together.")], Weather, Time));
            var calls = events.OfType<ModelToolCallCompleted>().Select(e => e.Call).ToList();

            calls.Count.ShouldBeGreaterThan(0, "no tool call at all");

            if (calls.Count == 1) output.WriteLine("NOTE: the provider returned the two calls one per turn, not in parallel (acceptable).");

            calls.Select(c => c.Id).Distinct().Count().ShouldBe(calls.Count, "tool call ids are not distinct");
            calls.ShouldAllBe(c => HasStringArgument(c, "city"));
        });
    }

    [Fact]
    public async Task HistoryWithAnEarlierTextOnlyAssistantTurn_IsAccepted()
    {
        await Live("history", async run =>
        {
            var events = await run.Send(Request([ModelMessage.FromUser("My name is Sam."), ModelMessage.FromAssistant("Nice to meet you, Sam."), ModelMessage.FromUser("What is my name?")]));

            events.Finished().Message.Text.ShouldContain("Sam", Case.Insensitive);
        });
    }

    [Fact]
    public async Task TinyMaxOutputTokens_StopsWithMaxTokens()
    {
        await Live("max-tokens", async run =>
        {
            var events = await run.Send(Request([ModelMessage.FromUser("Write a detailed 500 word essay about the sea.")]) with { MaxOutputTokens = 16 });

            events.Finished().StopReason.ShouldBe(ModelStopReason.MaxTokens);
        });
    }

    private static ModelRequest Request(IReadOnlyList<ModelMessage> messages, params ModelToolDefinition[] tools) => new() { SystemPrompt = SystemPrompt, Messages = messages, Tools = tools, MaxOutputTokens = 1024 };

    private static bool HasStringArgument(ModelToolCall call, string key)
    {
        using var doc = JsonDocument.Parse(call.ArgumentsJson);

        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String && value.GetString().Length > 0;
    }

    private async Task Live(string scenario, Func<LiveRun, Task> body)
    {
        var settings = LiveModelSettings.FromEnvironment();

        if (settings == null) return;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var recorder = new LiveModelRecorder(settings.ApiKey);
        var client = BuildRegistry(recorder).Resolve(settings.Format);

        try
        {
            await body(new LiveRun(client, settings.ToConnection(client), cts.Token)).ConfigureAwait(false);
        }
        finally
        {
            if (settings.RecordDir != null) recorder.Save(settings.RecordDir, settings.Format, scenario);
        }
    }

    private static ModelClientRegistry BuildRegistry(LiveModelRecorder recorder)
    {
        var factory = new Mock<ISquidHttpClientFactory>();

        factory.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(recorder, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan });

        var http = new ModelHttp(factory.Object);

        return new ModelClientRegistry([new OpenAiChatModelClient(http), new AnthropicModelClient(http)]);
    }

    private sealed class LiveRun(IModelClient client, ModelConnection connection, CancellationToken ct)
    {
        public async Task<List<ModelStreamEvent>> Send(ModelRequest request)
        {
            var events = new List<ModelStreamEvent>();

            await foreach (var ev in client.StreamAsync(connection, request, ct).ConfigureAwait(false)) events.Add(ev);

            return events;
        }
    }
}
