using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Reading.Exceptions;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Services.Security.Redaction.Exceptions;
using Squid.Core.Settings.Publishing;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>
/// One question to a model, whatever it is about. The model has a few tools of ours and no other way to have an effect: what it proposes only counts for what the text it was sent itself shows. How much is sent, how often it is
/// asked and for how long is decided here. Used once.
/// </summary>
internal abstract class AdviceTalk(PackageAdviceSetting setting, IAdviceCalls calls)
{
    private readonly List<ModelMessage> _messages = [];
    private readonly List<PackageProposal> _proposals = [];
    private int _written;
    private int _dropped;

    protected List<AdviceFileSent> Files { get; } = [];

    protected FailureExplanation Explanation { get; private set; }

    /// <summary>The words the model is asked with, and the tools it has.</summary>
    protected abstract (string System, IReadOnlyList<ModelToolDefinition> Tools) Words { get; }

    /// <summary>The first message: all that is sent before the model says anything.</summary>
    protected abstract Task<string> IntroduceAsync(AdviceModel model, CancellationToken ct);

    /// <summary>One answer for each call, in the same order.</summary>
    protected abstract Task<List<ModelMessage>> AnswerAsync(IReadOnlyList<ModelToolCall> asked, CancellationToken ct);

    protected abstract (PackageProposal Proposal, string Refusal) Check(PackageProposal said);

    public async Task<AdviceAnswer> AskAsync(CancellationToken ct)
    {
        using var limited = CancellationTokenSource.CreateLinkedTokenSource(ct);

        limited.CancelAfter(setting.MaxTime);

        try
        {
            await StartAsync(limited.Token).ConfigureAwait(false);
            await TalkAsync(limited.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AdviceFailedException(PackageAdviceResultCodes.ModelTimedOut);
        }
        catch (Exception ex) when (CodeOf(ex) is { } code)
        {
            throw new AdviceFailedException(code, ex);
        }

        Log.Information("Package advice: {Kept} proposals kept, {Dropped} dropped, {Files} files sent", _proposals.Count, _dropped, Files.Count);

        return new AdviceAnswer(_proposals, Files) { Explanation = Explanation };
    }

    private static string CodeOf(Exception ex) => ex switch
    {
        ModelUnauthorizedException or ModelNotFoundException or ModelRateLimitedException or ModelRedirectedException => PackageAdviceResultCodes.ModelRefused,
        ModelResponseInvalidException { StatusCode: >= 400 and < 500 } => PackageAdviceResultCodes.ModelRefused,
        ModelResponseInvalidException => PackageAdviceResultCodes.AnswerUnusable,
        ModelCallException => PackageAdviceResultCodes.ModelUnreachable,
        PackageContentChangedException => PackageAdviceResultCodes.PackageChanged,
        BuiltInPackageNotFoundException or BuiltInPackageNoLongerStoredException or PackageTooLargeException or PackageArchiveLimitExceededException or PackageArchiveRejectedException or PackageReadingTimedOutException or RedactionTimedOutException => PackageAdviceResultCodes.PackageUnreadable,
        _ => null
    };

    // ── The turns ───────────────────────────────────────────────────────────

    private async Task StartAsync(CancellationToken ct)
    {
        var model = await calls.AllowAsync(ct).ConfigureAwait(false);

        _messages.Add(ModelMessage.FromUser(await IntroduceAsync(model, ct).ConfigureAwait(false)));
    }

    private async Task TalkAsync(CancellationToken ct)
    {
        for (var turn = 1; turn <= setting.MaxTurns; turn++)
        {
            var model = await calls.AllowAsync(ct).ConfigureAwait(false);
            var most = MostToWrite(model);

            if (_written + most > model.ContextWindowTokens / 2) return;

            var said = await CallAsync(model, most, ct).ConfigureAwait(false);

            if (said.Message.ToolCalls.Count == 0)
            {
                EnsureIsAnAnswer(said);
                return;
            }

            _messages.Add(said.Message);
            _messages.AddRange(await AnswerAsync(said.Message.ToolCalls, ct).ConfigureAwait(false));

            if (_proposals.Count >= setting.MaxProposals) return;
        }
    }

    // As the assistant's own setting has it, but never more than a question may cost, and at least two turns have to fit.
    private int MostToWrite(AdviceModel model) => Math.Min(Math.Min(model.Connection.MaxOutputTokens ?? setting.MaxOutputTokens, setting.MaxOutputTokens), model.ContextWindowTokens / 4);

    private async Task<ModelFinished> CallAsync(AdviceModel model, int most, CancellationToken ct)
    {
        var request = new ModelRequest { SystemPrompt = Words.System, Messages = _messages.ToList(), Tools = Words.Tools, MaxOutputTokens = most };
        ModelFinished finished = null;

        await foreach (var part in model.Client.StreamAsync(model.Connection, request, ct).ConfigureAwait(false)) finished = part as ModelFinished ?? finished;

        if (finished == null) throw new AdviceFailedException(PackageAdviceResultCodes.AnswerUnusable);

        _written += finished.Usage?.OutputTokens ?? 0;

        if (finished.Usage != null) await calls.SpentAsync(finished.Usage, ct).ConfigureAwait(false);

        return finished;
    }

    // "Done" is an answer, also with nothing suggested. Being cut off, or silent, before anything was suggested is none.
    private void EnsureIsAnAnswer(ModelFinished said)
    {
        if (_proposals.Count == 0 && Explanation == null && (said.StopReason == ModelStopReason.MaxTokens || string.IsNullOrWhiteSpace(said.Message.Text)))
            throw new AdviceFailedException(PackageAdviceResultCodes.AnswerUnusable);
    }

    // ── What it says ────────────────────────────────────────────────────────

    protected ModelMessage AnswerProposal(ModelToolCall call)
    {
        if (_proposals.Count >= setting.MaxProposals) return ModelMessage.FromToolResult(call.Id, "That is enough.", isError: true);

        var (proposal, refusal) = Check(AdviceToolArguments.ProposalOf(call));

        if (proposal == null) return Refuse(call, refusal);

        _proposals.Add(proposal);

        return ModelMessage.FromToolResult(call.Id, "Noted.");
    }

    protected ModelMessage AnswerExplanation(ModelToolCall call, FailureExplanation explanation, string refusal)
    {
        if (Explanation != null) return ModelMessage.FromToolResult(call.Id, "That is enough.", isError: true);

        if (explanation == null) return Refuse(call, refusal);

        Explanation = explanation;

        return ModelMessage.FromToolResult(call.Id, "Noted.");
    }

    private ModelMessage Refuse(ModelToolCall call, string refusal)
    {
        _dropped++;

        return ModelMessage.FromToolResult(call.Id, refusal, isError: true);
    }
}
