using System.Text.RegularExpressions;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;

namespace Squid.Core.Services.AiAgents.Contract;

/// <summary>
/// How the operation search narrows and orders the catalog, as pure functions. <see cref="Visible"/> leaves out what an AI agent can never send
/// (human-only, interactive-session-only, or needing a plan it cannot have) and, best-effort, what needs a permission the caller holds nowhere
/// (one waived for the caller's own resources does not count); the pipeline still decides every call. <see cref="Rank"/> scores each query term
/// against the operation id, summary and path, best first, the operation id breaking ties; only an empty query lists everything (one with
/// no word in it, only punctuation, matches nothing).
/// </summary>
public static partial class OperationSearch
{
    private const int ExactIdWord = 6;
    private const int PartialIdWord = 4;
    private const int ExactSummaryWord = 3;
    private const int PartialSummaryWord = 2;
    private const int PathWord = 1;
    private const int MinimumPartialLength = 3;

    public static IEnumerable<CatalogedOperation> Visible(IEnumerable<CatalogedOperation> operations, IReadOnlySet<string> heldPermissions, string kind) => operations.Where(o => IsReachable(o) && IsOfKind(o.Operation, kind) && HoldsEnough(o, heldPermissions));

    public static IReadOnlyList<AgentOperationDto> Rank(IEnumerable<AgentOperationDto> operations, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return operations.OrderBy(o => o.OperationId, StringComparer.Ordinal).ToList();

        var terms = WordsOf(query);

        return operations.Select(o => (Operation: o, Score: ScoreOf(o, terms))).Where(s => s.Score > 0).OrderByDescending(s => s.Score).ThenBy(s => s.Operation.OperationId, StringComparer.Ordinal).Select(s => s.Operation).ToList();
    }

    private static bool IsReachable(CatalogedOperation operation) => !operation.Operation.Agent.HumanOnly && !operation.InteractiveSessionOnly && operation.Operation.Agent.PlanRequired != AgentOperationFacts.PlanNotAvailable;

    private static bool IsOfKind(AgentOperationDto operation, string kind) => string.IsNullOrEmpty(kind) || kind == SearchOperationsRequest.AnyKind || operation.Kind == kind;

    private static bool HoldsEnough(CatalogedOperation operation, IReadOnlySet<string> held) =>
        operation.Permissions.All(p => p.UnlessSelf || p.UnlessNamed != null || held.Contains(p.Name) || (p.InRunbookContext != null && held.Contains(p.InRunbookContext)));

    private static int ScoreOf(AgentOperationDto operation, IReadOnlyList<string> terms)
    {
        var idWords = WordsOf(operation.OperationId);
        var summaryWords = WordsOf(operation.Summary);
        var pathWords = WordsOf(operation.Path);

        return terms.Sum(term => Math.Max(Math.Max(Score(term, idWords, ExactIdWord, PartialIdWord), Score(term, summaryWords, ExactSummaryWord, PartialSummaryWord)), Score(term, pathWords, PathWord, PathWord)));
    }

    private static int Score(string term, IReadOnlyList<string> words, int exact, int partial)
    {
        if (words.Contains(term)) return exact;

        return words.Any(w => IsPartial(term, w)) ? partial : 0;
    }

    // "environment" finds "environments" and the other way round; a short term ("a", "id") never matches part of a word.
    private static bool IsPartial(string term, string word) => Math.Min(term.Length, word.Length) >= MinimumPartialLength && (word.StartsWith(term, StringComparison.Ordinal) || term.StartsWith(word, StringComparison.Ordinal));

    // Words of free text, of an operation id (Environment_UpdateEnvironment → environment, update, environment) and of a path, lower case.
    private static IReadOnlyList<string> WordsOf(string text) => string.IsNullOrWhiteSpace(text) ? [] : Word().Matches(text).Select(m => m.Value.ToLowerInvariant()).ToList();

    [GeneratedRegex(@"[A-Z]?[a-z]+|[A-Z]+(?![a-z])|[0-9]+")]
    private static partial Regex Word();
}
