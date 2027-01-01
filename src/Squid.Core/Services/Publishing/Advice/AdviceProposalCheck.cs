using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Publishing.Inspectors.Parts;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Security.Redaction;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>
/// Decides which of a model's proposals a person gets to see. The model read text a stranger wrote, so nothing it says is believed: the kind is one of ours, the quote stands on the named line of a file it was sent, and the
/// value stands in the quote. What does not hold is dropped, with a reason the model may read and that repeats nothing it wrote.
/// </summary>
internal static class AdviceProposalCheck
{
    public const int MaxReasonLength = 300;
    public const int MaxQuoteLength = 200;
    public const int MaxPathLength = 200;
    public const int MaxVariableNameLength = 200;

    private static readonly Regex VariableNamePattern = Pattern(@"^[A-Za-z_][A-Za-z0-9_]*\z");
    private static readonly Regex PagePattern = Pattern(@"^/(?!/)[A-Za-z0-9_\-./]*\z");
    private static readonly Regex Address = Pattern(@"(?:[A-Za-z][A-Za-z0-9+.\-]{1,20}:/{0,2}|www\.)\S+");
    private static readonly Regex Blanks = Pattern(@"\s+");

    public static bool IsVariableName(string name) => name is { Length: <= MaxVariableNameLength } && VariableNamePattern.IsMatch(name);

    /// <summary>Exactly one of the two is null.</summary>
    public static (PackageProposal Proposal, string Refusal) Check(PackageProposal said, AdviceEvidence evidence)
    {
        if (RefusalOf(said, evidence) is { } refusal) return (null, refusal);

        var proposal = Clean(said);

        evidence.Accept(proposal);

        return (proposal, null);
    }

    /// <summary>Exactly one of the two is null. The words are the model's; the line they rest on has to be there.</summary>
    public static (FailureExplanation Explanation, string Refusal) CheckExplanation(FailureExplanation said, string source, AdviceEvidence evidence)
    {
        if (RefusalOfQuote(new PackageProposal { File = source, Line = said.Line, Quote = said.Quote }, evidence) is { } refusal) return (null, refusal);
        if (PlainText(said.Text, MaxReasonLength) is not { Length: > 0 } text) return (null, "The text is missing.");

        return (new FailureExplanation { Text = text, Line = said.Line, Quote = Shorten(OneLine(said.Quote), MaxQuoteLength) }, null);
    }

    private static string RefusalOf(PackageProposal said, AdviceEvidence evidence)
    {
        var proof = said.Kind switch
        {
            PackageProposalKinds.Dockerfile => RefusalOfDockerfile(said, evidence),
            PackageProposalKinds.Port => RefusalOfQuote(said, evidence) ?? RefusalOfPort(said),
            PackageProposalKinds.HealthPath => RefusalOfQuote(said, evidence) ?? RefusalOfPage(said),
            PackageProposalKinds.Variable => RefusalOfQuote(said, evidence) ?? RefusalOfVariable(said, evidence),
            _ => "This kind of proposal does not exist."
        };

        return proof ?? (evidence.IsKnown(said.Kind, said.Name) ? "This is known already." : null);
    }

    // The file is there, which is all there is to prove.
    private static string RefusalOfDockerfile(PackageProposal said, AdviceEvidence evidence)
        => said.Value != null && evidence.HasFile(said.Value) && ProjectDockerfiles.FilesToRead.Any(f => PackageFilePattern.IsPattern(f) ? PackageFilePattern.Matches(f, said.Value) : f == said.Value) ? null : "The package has no such Dockerfile.";

    private static string RefusalOfQuote(PackageProposal said, AdviceEvidence evidence)
    {
        if (said.File == null || !evidence.WasSent(said.File)) return "The file is not one you have read.";
        if (string.IsNullOrWhiteSpace(said.Quote)) return "The quote is missing.";

        return evidence.LineOf(said.File, said.Line ?? 0)?.Contains(said.Quote.Trim(), StringComparison.Ordinal) == true ? null : "The quote is not on that line of the file.";
    }

    private static string RefusalOfPort(PackageProposal said)
    {
        if (!int.TryParse(said.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535 || said.Value[0] == '0') return "The port has to be a number between 1 and 65535.";

        return StandsIn(said.Quote, said.Value) ? null : "The port is not in the quote.";
    }

    private static string RefusalOfPage(PackageProposal said)
    {
        if (said.Value is not { Length: <= MaxPathLength } page || !PagePattern.IsMatch(page) || page.Split('/').Contains("..")) return "The page has to be a plain path that begins with a slash.";

        return StandsIn(said.Quote, page) ? null : "The page is not in the quote.";
    }

    private static string RefusalOfVariable(PackageProposal said, AdviceEvidence evidence)
    {
        if (!IsVariableName(said.Name)) return "The name is not one a variable can have.";
        if (!IsNameProved(said, evidence)) return "The name is not in the quote.";

        return string.IsNullOrEmpty(said.Value) || StandsIn(said.Quote, said.Value) ? null : "The value is not in the quote.";
    }

    // Redis__Host is written as "Redis": { "Host": ... } in the file: every part is there, and the last one is on the line that is quoted.
    private static bool IsNameProved(PackageProposal said, AdviceEvidence evidence)
    {
        if (StandsIn(said.Quote, said.Name)) return true;

        var parts = said.Name.Split("__");

        return parts.Length > 1 && parts.All(p => p.Length > 0) && StandsIn(said.Quote, parts[^1]) && parts.All(part => evidence.Anywhere(said.File, line => StandsIn(line, part)));
    }

    // As a word of its own: 300 is not in 3000, nor HOST in REDIS_HOST, nor /health in /healthz.
    private static bool StandsIn(string text, string value)
    {
        for (var at = text.IndexOf(value, StringComparison.Ordinal); at >= 0; at = text.IndexOf(value, at + 1, StringComparison.Ordinal))
            if ((at == 0 || !IsPartOfWord(text[at - 1]) || !IsPartOfWord(value[0])) && (at + value.Length == text.Length || !ContinuesValue(text[at + value.Length], value))) return true;

        return false;
    }

    private static bool ContinuesValue(char next, string value) => IsPartOfWord(next) || (next is '/' or '-' && value[0] == '/');

    private static bool IsPartOfWord(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static PackageProposal Clean(PackageProposal said)
    {
        var isFile = said.Kind == PackageProposalKinds.Dockerfile;
        var isVariable = said.Kind == PackageProposalKinds.Variable;
        var isSecret = isVariable && (said.IsSecret || said.Quote.Contains(SecretRedactor.Marker, StringComparison.Ordinal) || VariableClassifier.NamesSecret(said.Name, said.Value));

        return new PackageProposal
        {
            Kind = said.Kind,
            Name = isVariable ? said.Name : null,
            Value = isVariable ? HarmlessValue(said, isSecret) : said.Value,
            IsSecret = isSecret,
            Reason = PlainText(said.Reason, MaxReasonLength),
            File = isFile ? said.Value : said.File,
            Line = isFile ? null : said.Line,
            Quote = isFile ? null : Shorten(OneLine(said.Quote), MaxQuoteLength)
        };
    }

    // The same rule by which Squid keeps the value of an example file: only one that is known to be harmless.
    private static string HarmlessValue(PackageProposal said, bool isSecret)
        => isSecret || string.IsNullOrEmpty(said.Value) ? null : VariableClassifier.Classify(new ExampleVariable(said.Name, said.Value, said.Line ?? 0), said.File).Value;

    // Nothing to follow and nothing to be fooled by: no address, no hidden character, one line.
    private static string PlainText(string text, int maxLength) => Shorten(Blanks.Replace(Address.Replace(OneLine(text), "…"), " ").Trim(), maxLength);

    private static string OneLine(string text) => new string((text ?? string.Empty).Select(c => c is '\t' or '\r' or '\n' ? ' ' : c).Where(c => !PersonText.HasHiddenCharacters(c.ToString())).ToArray()).Trim();

    private static string Shorten(string text, int maxLength) => text.Length <= maxLength ? text : text[..(maxLength - 1)] + "…";

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
}
