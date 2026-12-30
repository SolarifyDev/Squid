using System.Collections.Generic;
using System.Linq;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Kubernetes.Rendering;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Ssh.Rendering;
using Squid.Core.Services.DeploymentExecution.Tentacle.Rendering;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Handlers;

/// <summary>A script step that names a variable prefix gets those variables as a private file beside the script; a step that names none is exactly as before.</summary>
public class ScriptVariablesFileTests
{
    private const string Prefix = "App.Env.";

    [Fact]
    public void TheNamesScriptsAndProcessesUse_ArePinned()
    {
        ScriptVariablesFile.FileName.ShouldBe("squid-variables.txt");
        SpecialVariables.Action.ScriptVariablesFilePrefix.ShouldBe("Squid.Action.Script.VariablesFilePrefix");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task WithoutAPrefix_NoFileIsSent(string prefix)
    {
        var intent = await DescribeAsync(prefix, Variable("App.Env.TOKEN", "s3cret"));

        intent.Assets.ShouldBeEmpty();
    }

    [Fact]
    public async Task WithAPrefix_TheVariablesThatStartWithIt_AreAPrivateFile_AndNothingElseIs()
    {
        var intent = await DescribeAsync(Prefix, Variable("App.Env.TOKEN", "s3cret", sensitive: true), Variable("Another.Longer.Name", "no"), Variable("App.Env.", "no name"), Variable("App.Env.A", null));

        var file = intent.Assets.ShouldHaveSingleItem();

        file.RelativePath.ShouldBe("squid-variables.txt");
        file.IsPrivate.ShouldBeTrue("a sensitive value may be in it");
        Text(file).ShouldBe("A \nTOKEN czNjcmV0\n");
        intent.ScriptBody.ShouldBe("run");
    }

    [Fact]
    public async Task APrefixNoVariableStartsWith_StillSendsTheFile_SoTheScriptNeedNotAsk()
    {
        var intent = await DescribeAsync(Prefix, Variable("Other", "no"));

        Text(intent.Assets.ShouldHaveSingleItem()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("two\nlines\r\n")]
    [InlineData("quotes ' \" $HOME `id` \\ = #")]
    [InlineData("中文 🦑")]
    public async Task AnyValue_ArrivesAsItIs(string value)
    {
        var intent = await DescribeAsync(Prefix, Variable("App.Env.X", value));

        var line = Text(intent.Assets[0]).TrimEnd('\n');

        line.ShouldStartWith("X ");
        Encoding.UTF8.GetString(Convert.FromBase64String(line[2..])).ShouldBe(value);
    }

    [Fact]
    public async Task AValueThatNamesAnotherVariable_IsFilledIn()
    {
        var intent = await DescribeAsync(Prefix, Variable("App.Env.URL", "db://#{Password}@host"), Variable("Password", "s3cret", sensitive: true));

        Text(intent.Assets[0]).ShouldBe($"URL {Convert.ToBase64String("db://s3cret@host"u8)}\n");
    }

    [Fact]
    public async Task NamesThatDifferOnlyInCase_AreOneVariable_AndTheLastOneCounts()
    {
        var intent = await DescribeAsync(Prefix, Variable("App.Env.Token", "first"), Variable("app.env.TOKEN", "last"));

        Text(intent.Assets[0]).ShouldBe($"TOKEN {Convert.ToBase64String("last"u8)}\n");
    }

    [Theory]
    [InlineData("A B")]
    [InlineData("A=B")]
    [InlineData("#A")]
    [InlineData("A\n")]
    [InlineData("A\0")]
    public async Task ANameThatWouldBreakTheFile_FailsTheStep_WithoutSayingTheValue(string name)
    {
        var failure = await Should.ThrowAsync<DeploymentValidationException>(() => DescribeAsync(Prefix, Variable(Prefix + name, "s3cret")));

        failure.Message.ShouldContain("Rename the variable");
        failure.Message.ShouldNotContain("s3cret");
    }

    [Theory]
    [InlineData("ConnectionStrings:Default")]
    [InlineData("Logging.Level")]
    [InlineData("_x-1#")]
    public async Task NamesOtherToolsUse_AreSent(string name)
    {
        var intent = await DescribeAsync(Prefix, Variable(Prefix + name, "v"));

        Text(intent.Assets[0]).ShouldBe($"{name} dg==\n");
    }

    public static TheoryData<IIntentRenderer> Renderers => new()
    {
        new ServerIntentRenderer(), new SshIntentRenderer(), new TentacleListeningIntentRenderer(), new TentaclePollingIntentRenderer(),
        new KubernetesAgentIntentRenderer(), new KubernetesApiIntentRenderer(new KubernetesApiContextScriptBuilder())
    };

    [Theory]
    [MemberData(nameof(Renderers))]
    public async Task EveryTransport_SendsAScriptStepsFiles_AndNoneWhenThereAreNone(IIntentRenderer renderer)
    {
        // A Python script, which no transport puts a cluster login around.
        var context = Context(renderer);
        var with = await renderer.RenderAsync(await DescribeAsync(Prefix, Variable("App.Env.TOKEN", "s3cret")), context, CancellationToken.None);
        var without = await renderer.RenderAsync(await DescribeAsync(null, Variable("App.Env.TOKEN", "s3cret")), context, CancellationToken.None);

        with.DeploymentFiles.ShouldHaveSingleItem().IsPrivate.ShouldBeTrue();
        with.ScriptBody.ShouldNotContain("czNjcmV0");
        without.DeploymentFiles.ShouldBeEmpty();
        without.ScriptBody.ShouldBe(with.ScriptBody);
    }

    private static async Task<RunScriptIntent> DescribeAsync(string prefix, params VariableDto[] variables)
    {
        var action = new DeploymentActionDto { Name = "run", ActionType = SpecialVariables.ActionTypes.Script, Properties = [Property(SpecialVariables.Action.ScriptBody, "run"), Property(SpecialVariables.Action.ScriptSyntax, SpecialVariables.ScriptSyntax.Python)] };

        if (prefix != null) action.Properties.Add(Property(SpecialVariables.Action.ScriptVariablesFilePrefix, prefix));

        var context = new ActionExecutionContext { Step = new DeploymentStepDto { Name = "step" }, Action = action, Variables = variables.ToList() };

        return (RunScriptIntent)await ((IActionHandler)new RunScriptActionHandler(new Mock<IGitScriptSourceReader>(MockBehavior.Strict).Object)).DescribeIntentAsync(context, CancellationToken.None);
    }

    private static IntentRenderContext Context(IIntentRenderer renderer) => new()
    {
        Target = new DeploymentTargetContext { Machine = new Machine { Id = 1, Name = "m" }, CommunicationStyle = renderer.CommunicationStyle, EndpointContext = new EndpointContext() },
        Step = new DeploymentStepDto { Name = "step" },
        EffectiveVariables = [],
        VariableDictionary = VariableDictionaryFactory.Create([]),
        ServerTaskId = 1,
        PackageReferences = []
    };

    private static DeploymentActionPropertyDto Property(string name, string value) => new() { PropertyName = name, PropertyValue = value };

    private static VariableDto Variable(string name, string value, bool sensitive = false) => new() { Name = name, Value = value, IsSensitive = sensitive };

    private static string Text(DeploymentFile file) => Encoding.UTF8.GetString(file.Content);
}
