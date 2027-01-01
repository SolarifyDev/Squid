using System.Text;
using Squid.Core.Services.Assistant.Models.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Reading;
using Squid.Core.Services.Packages.Reading.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Services.Security.Redaction.Exceptions;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Core.Settings.Publishing;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>
/// One question to a model about one package. The model has two tools: it may ask for a file of our own list, and it may propose something, which only counts for what the package itself shows. How much of the package is sent is
/// decided here. Used once.
/// </summary>
internal sealed class AdviceConversation(IPackageTextReader reader, PackageAdviceSetting setting, PackageReadingSetting reading, AdviceQuestion question, IAdviceCalls calls) : AdviceTalk(setting, calls)
{
    // Low on purpose: three bytes are less than one token of English and about one of Chinese.
    private const int BytesPerToken = 3;

    private AdviceEvidence _evidence;
    private int _bytesLeft;
    private int _filesLeft = setting.MaxFilesAskedFor;

    // ── What is sent with the question ──────────────────────────────────────

    protected override (string System, IReadOnlyList<ModelToolDefinition> Tools) Words => (AdvicePrompt.System, AdvicePrompt.Tools);

    protected override (PackageProposal Proposal, string Refusal) Check(PackageProposal said) => AdviceProposalCheck.Check(said, _evidence);

    protected override async Task<string> IntroduceAsync(AdviceModel model, CancellationToken ct)
    {
        _bytesLeft = Math.Min(setting.MaxBytes, model.ContextWindowTokens / 2 * BytesPerToken);

        var texts = await ReadAsync(AdviceFiles.ToStartWith, ct).ConfigureAwait(false);

        _evidence = new AdviceEvidence(texts.Names, KnownFrom(question.Facts));

        return Introduce(texts, ct);
    }

    // Names and facts get a quarter each at most, so there is always room for files.
    private string Introduce(PackageTexts texts, CancellationToken ct)
    {
        var room = Math.Min(setting.MaxBytesAtStart, _bytesLeft / 2);
        var known = AdvicePrompt.Names(texts.Names, texts.FileCount, room / 4) + AdvicePrompt.Facts(question.Facts, reading.MaxTimePerFile, room / 4, ct);
        var message = new StringBuilder(known);

        room -= Take(known);

        foreach (var file in texts.Files)
        {
            if (Files.Count >= setting.MaxFilesAtStart) break;
            if (Show(file, room) is not { } text) continue;

            room -= SizeOf(text);
            message.Append(text);
        }

        return message.ToString();
    }

    private static IEnumerable<string> KnownFrom(PackageFacts facts)
    {
        if (facts.Is(PackageFactKeys.MarkerDockerfile)) yield return PackageProposalKinds.Dockerfile;
        if (facts.Get(PackageFactKeys.DockerfileExposePort) != null || facts.Get(PackageFactKeys.SquidRunPort) != null) yield return PackageProposalKinds.Port;
        if (facts.Get(PackageFactKeys.SquidHealthPath) != null) yield return PackageProposalKinds.HealthPath;

        foreach (var variable in facts.Variables ?? []) yield return AdviceEvidence.KeyOf(PackageProposalKinds.Variable, variable.Name);
    }

    // Of a file whose path holds something nobody sees, nothing is sent or proposed. The database would refuse some of these characters, and the answer with them.
    private async Task<PackageTexts> ReadAsync(IReadOnlyList<string> files, CancellationToken ct)
    {
        var texts = await reader.ReadAsync(new PackageTextRequest(question.FeedId, question.PackageId, question.Version, question.Sha256, files), ct).ConfigureAwait(false);

        return texts with { Names = texts.Names.Where(n => !PersonText.HasHiddenCharacters(n)).ToList(), Files = texts.Files.Where(f => !PersonText.HasHiddenCharacters(f.Path)).ToList() };
    }

    /// <summary>The file as the model gets it, or null when there is no room for all of it. Only what was shown can prove anything.</summary>
    private string Show(PackageTextContent file, int room)
    {
        var text = AdvicePrompt.File(file);
        var size = SizeOf(text);

        if (size > room) return null;

        Take(text);

        Files.Add(new AdviceFileSent(file.Path, size));
        _evidence.Sent(file);

        return text;
    }

    private int Take(string text)
    {
        var size = SizeOf(text);

        _bytesLeft -= size;

        return size;
    }

    private static int SizeOf(string text) => Encoding.UTF8.GetByteCount(text);

    // ── The two tools ───────────────────────────────────────────────────────

    protected override async Task<List<ModelMessage>> AnswerAsync(IReadOnlyList<ModelToolCall> asked, CancellationToken ct)
    {
        var files = await ReadAskedForAsync(asked, ct).ConfigureAwait(false);

        return asked.Select(call => Answer(call, files)).ToList();
    }

    private ModelMessage Answer(ModelToolCall call, Dictionary<string, PackageTextContent> files)
    {
        if (call.ArgumentsError != null) return ModelMessage.FromToolResult(call.Id, call.ArgumentsError, isError: true);

        return call.Name switch
        {
            AdvicePrompt.ReadFile => AnswerFile(call, files),
            AdvicePrompt.Propose => AnswerProposal(call),
            _ => ModelMessage.FromToolResult(call.Id, "There is no such tool.", isError: true)
        };
    }

    // Each read goes over the whole package, so what one turn asks for is read together.
    private async Task<Dictionary<string, PackageTextContent>> ReadAskedForAsync(IReadOnlyList<ModelToolCall> asked, CancellationToken ct)
    {
        var paths = asked.Where(c => c.Name == AdvicePrompt.ReadFile && c.ArgumentsError == null).Take(_filesLeft).Select(AdviceToolArguments.PathOf).ToList();

        _filesLeft -= paths.Count;

        var allowed = paths.Where(p => p != null && AdviceFiles.MayAskFor(p) && !_evidence.WasSent(p)).Distinct(StringComparer.Ordinal).ToList();

        if (allowed.Count == 0 || _bytesLeft <= 0) return [];

        return (await ReadAsync(allowed, ct).ConfigureAwait(false)).Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
    }

    private ModelMessage AnswerFile(ModelToolCall call, Dictionary<string, PackageTextContent> files)
    {
        var text = AdviceToolArguments.PathOf(call) is { } path && files.Remove(path, out var file) ? Show(file, _bytesLeft) : null;

        return ModelMessage.FromToolResult(call.Id, text ?? AdvicePrompt.NotAvailable, isError: text == null);
    }
}
