using Squid.Core.Settings.Publishing;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice.Failures;

/// <summary>One question to a model about one failed publish. It is sent the text the person read and has no way to ask for more, a file of the project least of all. Used once.</summary>
internal sealed class FailureConversation : AdviceTalk
{
    // How the output is called where other evidence is a file of the project. No package has a file of this name: an entry of an archive cannot end with a slash.
    private const string Output = "output/";

    private readonly FailureText _text;
    private readonly AdviceEvidence _evidence;

    public FailureConversation(FailureText text, PackageAdviceSetting setting, IAdviceCalls calls) : base(setting, calls)
    {
        _text = text;
        _evidence = new AdviceEvidence([], text.Parts.Variables.Select(name => AdviceEvidence.KeyOf(PackageProposalKinds.Variable, name)));
        _evidence.Sent(new PackageTextContent(Output, string.Join('\n', text.Parts.Output), 0));
    }

    protected override (string System, IReadOnlyList<ModelToolDefinition> Tools) Words => (FailurePrompt.System, FailurePrompt.Tools);

    protected override Task<string> IntroduceAsync(AdviceModel model, CancellationToken ct)
    {
        Files.Add(new AdviceFileSent(PackageProposalSources.Output, System.Text.Encoding.UTF8.GetByteCount(_text.Text)));

        return Task.FromResult(_text.Text);
    }

    protected override Task<List<ModelMessage>> AnswerAsync(IReadOnlyList<ModelToolCall> asked, CancellationToken ct) => Task.FromResult(asked.Select(Answer).ToList());

    private ModelMessage Answer(ModelToolCall call)
    {
        if (call.ArgumentsError != null) return ModelMessage.FromToolResult(call.Id, call.ArgumentsError, isError: true);

        return call.Name switch
        {
            FailurePrompt.Explain => Explain(call),
            FailurePrompt.Propose => AnswerProposal(call),
            _ => ModelMessage.FromToolResult(call.Id, "There is no such tool.", isError: true)
        };
    }

    private ModelMessage Explain(ModelToolCall call)
    {
        var (explanation, refusal) = AdviceProposalCheck.CheckExplanation(AdviceToolArguments.ExplanationOf(call), Output, _evidence);

        return AnswerExplanation(call, explanation, refusal);
    }

    protected override (PackageProposal Proposal, string Refusal) Check(PackageProposal said)
    {
        if (said.Kind is not (PackageProposalKinds.Port or PackageProposalKinds.HealthPath or PackageProposalKinds.Variable)) return (null, "This kind of proposal does not exist.");
        if (said.Kind == PackageProposalKinds.Port && said.Value == _text.Parts.Port || said.Kind == PackageProposalKinds.HealthPath && said.Value == _text.Parts.Page) return (null, "This is set already.");

        var (proposal, refusal) = AdviceProposalCheck.Check(said with { File = Output }, _evidence);

        return (proposal == null ? null : proposal with { File = null, Source = PackageProposalSources.Output }, refusal);
    }
}
