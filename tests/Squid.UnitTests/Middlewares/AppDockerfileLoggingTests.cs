using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Squid.Core.Middlewares.Logging;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Plans;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Events;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Requests.Plans;
using Squid.Message.Response;

namespace Squid.UnitTests.Middlewares;

/// <summary>The Dockerfile an app is given may hold what nobody recognised as a secret, so the log shows its length and its SHA-256, wherever a message or an answer carries it.</summary>
public class AppDockerfileLoggingTests
{
    private const string Text = "FROM nginx:1.27\nRUN echo private-thing\n";

    private static readonly string Kept = DockerfileOfApp.Write(Text);
    private static readonly string Script = $"read_squid_var DOCKERFILE \"the Dockerfile\" '{Convert.ToBase64String(Encoding.UTF8.GetBytes(Text))}'";

    // Each place on its own, so that the protection of one cannot hide that another's is gone. The note is what is shown instead of it.
    public static TheoryData<string, string> Messages() => new()
    {
        { "publish a package", Note(Text) },
        { "publish an app", Note(Text) },
        { "a plan is asked for", "[not logged]" },
        { "a plan is applied", "[not logged]" },
        { "a step is saved", Note(Kept) },
        { "a step's script is saved", Note(Script) }
    };

    public static TheoryData<string, string> Answers() => new()
    {
        { "the preview's build", Note(Text) },
        { "a plan's rich content", "[not logged]" },
        { "a plan's details", "[not logged, 2 items]" },
        { "a plan's current value", "[not logged]" },
        { "a plan's requested value", "[not logged]" },
        { "a confirmation's details", "[not logged, 2 items]" },
        { "a step that is read", Note(Kept) },
        { "a step's script that is read", Note(Script) }
    };

    [Theory]
    [MemberData(nameof(Messages))]
    public async Task AMessage_IsLoggedWithoutTheText(string place, string note)
    {
        var (sink, context, sut) = Harness(MessageOf(place));

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        ShouldShowOnly(note, sink.Events.Single());
    }

    [Theory]
    [MemberData(nameof(Answers))]
    public async Task AnAnswer_IsLoggedWithoutTheText(string place, string note)
    {
        var (sink, context, sut) = Harness(new PublishPackageCommand());
        context.SetupGet(c => c.Result).Returns(AnswerOf(place));

        await sut.AfterExecute(context.Object, CancellationToken.None);

        ShouldShowOnly(note, sink.Events.Single());
    }

    // An applied plan is written into the history of the space: what each operation is, never what it was shown with.
    [Fact]
    public void TheHistoryOfAnAppliedPlan_HasNoPlaceForDetails()
    {
        typeof(PlanAppliedOperationReference).GetProperties().Select(p => p.Name).ShouldBe(["Ref", "OperationId", "Summary", "Status"], ignoreOrder: true);
    }

    // The other properties of a step are what a log of it is for.
    [Fact]
    public async Task AnotherPropertyOfAStep_IsLoggedAsItWas()
    {
        var (sink, context, sut) = Harness(StepWith("Squid.Action.Script.Syntax", "Bash"));

        await sut.BeforeExecute(context.Object, CancellationToken.None);

        sink.Events.Single().RenderMessage().ShouldContain("Bash");
    }

    private static void ShouldShowOnly(string note, LogEvent logged)
    {
        var rendered = logged.RenderMessage();

        rendered.ShouldContain(note);
        rendered.ShouldNotContain("private-thing");
        rendered.ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(Text)));
    }

    private static string Note(string text) => $"[not logged, {text.Length} characters, SHA-256 {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()}]";

    private static JsonElement Body() => JsonSerializer.SerializeToElement(new { dockerfile = Text });

    private static IMessage MessageOf(string place) => place switch
    {
        "publish a package" => new PublishPackageCommand { Dockerfile = Text },
        "publish an app" => new PublishAppCommand { Dockerfile = Text },
        "a plan is asked for" => new CreatePlanRequest { Operations = [new PlanOperationDto { Body = Body() }] },
        "a plan is applied" => new ApplyPlanCommand { Operations = [new PlanOperationDto { Body = Body() }] },
        "a step is saved" => StepWith(SpecialVariables.Publishing.AppDockerfile, Kept),
        _ => StepWith(SpecialVariables.Action.ScriptBody, Script)
    };

    private static UpdateDeploymentStepCommand StepWith(string name, string value) => new() { Step = new CreateOrUpdateDeploymentStepModel { Actions = [new CreateOrUpdateDeploymentActionModel { Properties = [new ActionPropertyModel { PropertyName = name, PropertyValue = value }] }] } };

    private static object AnswerOf(string place) => place switch
    {
        "the preview's build" => new SquidResponse<PublishPreviewDto> { Data = new PublishPreviewDto { Build = new BuildDescription { Dockerfile = Text } } },
        "a plan's rich content" => PlanWith(new PlanOperationPreviewDto { Rich = Body() }),
        "a plan's details" => PlanWith(new PlanOperationPreviewDto { Details = [Text, Text] }),
        "a plan's current value" => PlanWith(new PlanOperationPreviewDto { Diff = new PlanDiffDto { Changes = [new PlanFieldChangeDto { Path = "/a", Current = Body() }] } }),
        "a plan's requested value" => PlanWith(new PlanOperationPreviewDto { Diff = new PlanDiffDto { Changes = [new PlanFieldChangeDto { Path = "/a", Requested = Body() }] } }),
        "a confirmation's details" => new SquidResponse<PlanConfirmationDto> { Data = new PlanConfirmationDto { Operations = [new PlanOperationSummaryDto { Details = [Text, Text] }] } },
        "a step that is read" => ReadStepWith(SpecialVariables.Publishing.AppDockerfile, Kept),
        _ => ReadStepWith(SpecialVariables.Action.ScriptBody, Script)
    };

    private static CreatePlanResponse PlanWith(PlanOperationPreviewDto operation) => new() { Data = new PlanDto { Operations = [operation] } };

    private static GetDeploymentStepResponse ReadStepWith(string name, string value) => new() { Data = new DeploymentStepDto { Actions = [new DeploymentActionDto { Properties = [new DeploymentActionPropertyDto { PropertyName = name, PropertyValue = value }] }] } };

    private static (CollectingSink Sink, Mock<IContext<IMessage>> Context, LoggerSpecification<IContext<IMessage>> Sut) Harness(IMessage message)
    {
        var sink = new CollectingSink();
        var context = new Mock<IContext<IMessage>>();
        context.SetupGet(c => c.Message).Returns(message);

        return (sink, context, new LoggerSpecification<IContext<IMessage>>(new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger()));
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
