using System.Linq;
using System.Reflection;
using System.Text.Json;
using Mediator.Net.Contracts;
using Mediator.Net.Context;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Core.Middlewares.Logging;
using Squid.Message.Attributes;
using Squid.Message.Commands.Assistant;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests.Assistant;
using Squid.Message.Response;

namespace Squid.UnitTests.Middlewares;

/// <summary>
/// What a person tells the assistant, and what it answers, is theirs: the log of a Mediator message and its result carries sizes and ids, never the conversation. The attribute that says so changes nothing
/// in what the API returns, and the guard walks every type of the conversation messages so a new text field cannot slip into the log unmarked.
/// </summary>
public class AssistantConversationLoggingTests
{
    private const string Secret = "my-prod-db-password-is-hunter2";

    [Fact]
    public async Task BeforeExecute_SendingAMessage_LogsItsLength_NotItsText()
    {
        var conversationId = Guid.NewGuid();
        var (sink, context, sut) = CreateHarness(new SendAssistantMessageCommand { ConversationId = conversationId, Text = Secret });

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();

        rendered.ShouldNotContain(Secret);
        rendered.ShouldContain(conversationId.ToString());
        rendered.ShouldContain($"[not logged, {Secret.Length} characters]");
    }

    [Fact]
    public async Task BeforeExecute_AnOversizedMessage_IsNotLoggedInFull_BeforeItIsRefused()
    {
        var oversized = new string('x', 5_000_000);
        var (sink, context, sut) = CreateHarness(new SendAssistantMessageCommand { ConversationId = Guid.NewGuid(), Text = oversized });

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();

        rendered.Length.ShouldBeLessThan(1000);
        rendered.ShouldContain("[not logged, 5000000 characters]");
    }

    [Fact]
    public async Task BeforeExecute_StartingAConversation_DoesNotLogItsTitle()
    {
        var (sink, context, sut) = CreateHarness(new CreateAssistantConversationCommand { SpaceId = 7, Title = Secret });

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();

        rendered.ShouldNotContain(Secret);
        rendered.ShouldContain("7");
    }

    [Fact]
    public async Task AfterExecute_ReadingAConversation_LogsCountsAndIds_NotTheTranscript()
    {
        var conversation = Transcript();
        var (sink, context, sut) = CreateHarness(new GetAssistantConversationRequest { ConversationId = conversation.Id });

        context.SetupGet(c => c.Result).Returns(new GetAssistantConversationResponse { Data = conversation });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        var rendered = sink.Events.Single().RenderMessage();

        rendered.ShouldNotContain(Secret);
        rendered.ShouldNotContain("tool-argument-value");
        rendered.ShouldNotContain("tool-result-value");
        rendered.ShouldNotContain("title-value");
        rendered.ShouldContain(conversation.Id.ToString());
        rendered.ShouldContain("[not logged, 3 items]");
        rendered.ShouldContain("Completed");
    }

    [Fact]
    public async Task AfterExecute_SendingAMessage_DoesNotLogTheEchoedMessage()
    {
        var (sink, context, sut) = CreateHarness(new SendAssistantMessageCommand { ConversationId = Guid.NewGuid(), Text = Secret });

        context.SetupGet(c => c.Result).Returns(new SendAssistantMessageResponse { Data = new AssistantMessageSentDto { Message = new AssistantMessageDto { Seq = 1, Role = "user", Text = Secret }, Run = new AssistantRunDto { Status = AssistantRunStatus.Queued } } });

        await sut.AfterExecute(context.Object, CancellationToken.None);

        sink.Events.Single().RenderMessage().ShouldNotContain(Secret);
    }

    [Fact]
    public void TheAttribute_ChangesNothingInTheJsonAnAnswerIsWrittenAs()
    {
        var conversation = Transcript();
        var json = JsonSerializer.Serialize(new GetAssistantConversationResponse { Data = conversation }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var message = JsonDocument.Parse(json).RootElement.GetProperty("data").GetProperty("messages")[1];

        json.ShouldContain("title-value");
        message.GetProperty("text").GetString().ShouldBe("tool-result-value");
        message.GetProperty("toolCalls")[0].GetProperty("argumentsJson").GetString().ShouldBe("{\"a\":\"tool-argument-value\"}");
        json.ShouldNotContain("not logged");
    }

    // The conversation messages: the commands and requests of one conversation, their responses, and every model they carry.
    private static readonly string[] ConversationMessages = ["CreateAssistantConversationCommand", "SendAssistantMessageCommand", "CancelAssistantRunCommand", "ListAssistantConversationsRequest", "GetAssistantConversationRequest", "GetAssistantRunRequest"];

    // Ids, kinds, statuses and counters say nothing of what was said; ErrorMessage is "a short, safe sentence; never a key or a provider's answer".
    private static readonly string[] NotContent = ["Id", "ConversationId", "ToolCallId", "Role", "Name", "Kind", "ErrorMessage", "Msg", "ErrorKind", "MissingPermission", "RunnerName", "Harness", "HarnessName"];

    [Fact]
    public void EveryTextOfAConversationMessage_ThatCarriesWhatWasSaid_IsMarkedNotLogged()
    {
        var unmarked = ConversationTypes().SelectMany(UnmarkedContent).Distinct().Order(StringComparer.Ordinal).ToList();

        unmarked.ShouldBeEmpty("a string that carries conversation content must be [NotLogged]; if it is an id or a status, name it in NotContent");
    }

    [Fact]
    public void TheGuard_SeesTheConversationTypes_AndTheTextsThatMustBeMarked()
    {
        var types = ConversationTypes().Select(t => t.Name).ToList();

        types.ShouldContain(nameof(SendAssistantMessageCommand));
        types.ShouldContain(nameof(AssistantMessageDto));
        types.ShouldContain(nameof(AssistantToolCallDto));
        types.ShouldContain(nameof(AssistantConversationDetailDto));
        Marked<SendAssistantMessageCommand>(nameof(SendAssistantMessageCommand.Text)).ShouldBeTrue();
        Marked<CreateAssistantConversationCommand>(nameof(CreateAssistantConversationCommand.Title)).ShouldBeTrue();
        Marked<AssistantConversationDto>(nameof(AssistantConversationDto.Title)).ShouldBeTrue();
        Marked<AssistantMessageDto>(nameof(AssistantMessageDto.Text)).ShouldBeTrue();
        Marked<AssistantMessageDto>(nameof(AssistantMessageDto.ToolCalls)).ShouldBeTrue();
        Marked<AssistantToolCallDto>(nameof(AssistantToolCallDto.ArgumentsJson)).ShouldBeTrue();
        Marked<AssistantConversationDetailDto>(nameof(AssistantConversationDetailDto.Messages)).ShouldBeTrue();
    }

    private static bool Marked<T>(string property) => typeof(T).GetProperty(property)!.IsDefined(typeof(NotLoggedAttribute), true);

    private static IEnumerable<string> UnmarkedContent(Type type) => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.PropertyType == typeof(string) && !NotContent.Contains(p.Name) && !p.IsDefined(typeof(NotLoggedAttribute), true)).Select(p => $"{type.Name}.{p.Name}");

    // Walks from the messages and their responses through every property type of the assistant's models, marked or not, so a model reached only through a marked list is checked too.
    private static List<Type> ConversationTypes()
    {
        var assembly = typeof(NotLoggedAttribute).Assembly;
        var names = ConversationMessages.Concat(ConversationMessages.Select(m => m.Replace("Command", "Response").Replace("Request", "Response"))).ToList();
        var roots = assembly.GetTypes().Where(t => names.Contains(t.Name)).ToList();
        var seen = new List<Type>();
        var pending = new Queue<Type>(roots);

        while (pending.TryDequeue(out var type))
        {
            if (seen.Contains(type)) continue;

            seen.Add(type);

            foreach (var inner in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Select(p => ModelTypeIn(p.PropertyType)).Where(t => t != null)) pending.Enqueue(inner);
        }

        return seen;
    }

    private static Type ModelTypeIn(Type type)
    {
        if (type.IsGenericType) type = type.GetGenericArguments().Last();

        return type.Namespace == "Squid.Message.Models.Assistant" && type.IsClass ? type : null;
    }

    private static AssistantConversationDetailDto Transcript() => new()
    {
        Id = Guid.NewGuid(),
        SpaceId = 7,
        Title = "title-value",
        Messages =
        [
            new AssistantMessageDto { Seq = 1, Role = "user", Text = Secret },
            new AssistantMessageDto { Seq = 2, Role = "tool", Text = "tool-result-value", ToolCalls = [new AssistantToolCallDto { Id = "c1", Name = "squid_call_read", ArgumentsJson = "{\"a\":\"tool-argument-value\"}" }] },
            new AssistantMessageDto { Seq = 3, Role = "assistant", Text = "answer" }
        ],
        LastRun = new AssistantRunDto { Status = AssistantRunStatus.Completed }
    };

    private static (CollectingSink Sink, Mock<IContext<IMessage>> Context, LoggerSpecification<IContext<IMessage>> Sut) CreateHarness(IMessage message)
    {
        var sink = new CollectingSink();
        var logger = new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var context = new Mock<IContext<IMessage>>();

        context.SetupGet(c => c.Message).Returns(message);

        return (sink, context, new LoggerSpecification<IContext<IMessage>>(logger));
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
