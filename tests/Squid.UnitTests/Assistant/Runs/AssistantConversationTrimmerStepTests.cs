using System.Linq;
using System.Text;
using System.Text.Json;
using Squid.Api.Assistant.Runs;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;
using Xunit.Abstractions;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>
/// OpenAI and DeepSeek cache by identical prefix, so a conversation that is cut differently on every call pays in full on every call. Once over its budget the conversation is cut in steps (down to about three
/// quarters of the budget) at points that are derived from the messages alone, so the following calls send the same start and only append.
/// </summary>
public class AssistantConversationTrimmerStepTests(ITestOutputHelper output)
{
    private const int Budget = 30_000;

    private static string Big(int n, char c = 'x') => new(c, n);

    private static ModelMessage Call(string id) => ModelMessage.FromAssistant(null, [new ModelToolCall(id, "squid_list_projects", "{\"keyword\":\"a\"}")]);

    private static IReadOnlyList<ModelMessage> Trim(IReadOnlyList<ModelMessage> messages, int budget = Budget) => AssistantConversationTrimmer.Trim(messages, budget, CancellationToken.None);

    // The messages of a request as the wire would carry them, one line each: what a provider's prefix cache compares.
    private static string Serialize(IReadOnlyList<ModelMessage> messages)
    {
        var text = new StringBuilder();

        foreach (var message in messages) text.AppendLine(JsonSerializer.Serialize(message));

        return text.ToString();
    }

    private static int CommonPrefix(string a, string b)
    {
        var n = Math.Min(a.Length, b.Length);
        var i = 0;

        while (i < n && a[i] == b[i]) i++;

        return i;
    }

    private sealed record Measurement(int Calls, int CallsThatRewroteTheStart, long ComparedChars, long SharedChars, int SmallestSharedPercent);

    // A conversation of `turns` turns, each a question, one or two tool calls with results of 2,000 to 12,000 characters, and an answer. A model call is made after the question and after each tool result batch.
    private Measurement Simulate(int turns, Func<IReadOnlyList<ModelMessage>, IReadOnlyList<ModelMessage>> trim, string label)
    {
        var random = new Random(20261216);
        var messages = new List<ModelMessage>();
        string previous = null;
        var calls = 0;
        var rewrote = 0;
        long compared = 0;
        long shared = 0;
        var smallestPercent = 100;
        var sharedPerCall = new List<int>();
        var steady = new List<(int Shared, int Previous)>();
        var turnNow = 0;

        void CallModel()
        {
            var sent = Serialize(trim(messages));

            if (previous != null)
            {
                var common = CommonPrefix(previous, sent);

                compared += previous.Length;
                shared += common;
                sharedPerCall.Add(common);

                if (turnNow >= 20) steady.Add((common, previous.Length));
                calls++;

                if (common < previous.Length) rewrote++;

                smallestPercent = Math.Min(smallestPercent, (int)(100L * common / previous.Length));
            }

            previous = sent;
        }

        for (var turn = 0; turn < turns; turn++)
        {
            turnNow = turn;
            messages.Add(ModelMessage.FromUser($"question {turn} " + Big(300, 'q')));
            CallModel();

            for (var c = 0; c < random.Next(1, 3); c++)
            {
                messages.Add(Call($"t{turn}-{c}"));
                messages.Add(ModelMessage.FromToolResult($"t{turn}-{c}", Big(random.Next(2_000, 12_000), (char)('a' + (turn + c) % 26))));
                CallModel();
            }

            messages.Add(ModelMessage.FromAssistant($"answer {turn} " + Big(600, 'a')));
        }

        sharedPerCall.Sort();

        output.WriteLine($"[{label}] {turns} turns, budget {Budget} tokens: {calls} calls compared; {rewrote} rewrote the start of the previous request; shared prefix {shared:N0} of {compared:N0} characters ({100.0 * shared / compared:F1} %); shared prefix per call: smallest {sharedPerCall[0]:N0}, median {sharedPerCall[sharedPerCall.Count / 2]:N0}, largest {sharedPerCall[^1]:N0} characters");

        output.WriteLine($"[{label}] from turn 20 on (well over budget): {steady.Count} calls, {steady.Count(x => x.Shared < x.Previous)} rewrote the start, shared prefix {steady.Sum(x => (long)x.Shared):N0} of {steady.Sum(x => (long)x.Previous):N0} characters ({100.0 * steady.Sum(x => (long)x.Shared) / steady.Sum(x => (long)x.Previous):F1} %)");

        return new Measurement(calls, rewrote, compared, shared, smallestPercent);
    }

    [Fact]
    public void OverAConversationOf60Turns_TheCallsShareTheirPrefix_ExceptAtTheStepsThatCutIt()
    {
        var m = Simulate(60, messages => Trim(messages), "stepped");

        (100.0 * m.SharedChars / m.ComparedChars).ShouldBeGreaterThan(85.0, "the prefix is reused almost entirely: only the steps rewrite it");
        m.CallsThatRewroteTheStart.ShouldBeLessThan(m.Calls / 6, "a step happens once per quarter of the budget, not on every call");
    }

    [Fact]
    public void BetweenTwoSteps_EachCallOnlyAppendsToTheOneBefore()
    {
        var messages = new List<ModelMessage>();
        IReadOnlyList<ModelMessage> before = null;
        var turn = 0;
        var appended = 0;
        var steps = 0;

        while (AssistantConversationTrimmer.Size(messages) < 4 * Budget)
        {
            messages.Add(ModelMessage.FromUser($"question {turn}"));
            messages.Add(Call($"c{turn}"));
            messages.Add(ModelMessage.FromToolResult($"c{turn}", Big(3_000, (char)('a' + turn % 26))));
            messages.Add(ModelMessage.FromAssistant($"answer {turn++}"));

            var kept = Trim(messages);

            if (before != null && Serialize(kept).StartsWith(Serialize(before))) appended++;
            else if (before != null) steps++;

            before = kept;
        }

        steps.ShouldBeGreaterThan(0);
        appended.ShouldBeGreaterThan(2 * steps, "most calls only append: the start of the request is the one the previous call sent");
    }

    [Fact]
    public void OnceOverBudget_TheConversationIsCutToAboutThreeQuartersOfIt()
    {
        var messages = new List<ModelMessage>();
        var cut = false;

        for (var turn = 0; !cut && turn < 200; turn++)
        {
            messages.AddRange([ModelMessage.FromUser($"question {turn}"), Call($"c{turn}"), ModelMessage.FromToolResult($"c{turn}", Big(400, 'r')), ModelMessage.FromAssistant($"answer {turn}")]);

            var kept = Trim(messages, 5_000);

            cut = kept.Count < messages.Count;

            if (!cut) continue;

            var size = AssistantConversationTrimmer.Size(kept);

            size.ShouldBeLessThanOrEqualTo(5_000 * AssistantConversationTrimmer.StepTargetPercent / 100);
            size.ShouldBeGreaterThan(5_000 * 60 / 100, "one turn of overshoot at most: it is a step, not a trim to the brim");
        }

        cut.ShouldBeTrue();
    }

    [Fact]
    public void TheCutPoints_AreDerivedFromTheMessagesAlone_TheSameMessagesGiveTheSameCut_WhateverWasTrimmedBefore()
    {
        var messages = new List<ModelMessage>();

        for (var turn = 0; turn < 80; turn++) messages.AddRange([ModelMessage.FromUser($"question {turn}"), Call($"c{turn}"), ModelMessage.FromToolResult($"c{turn}", Big(3_000, (char)('a' + turn % 26))), ModelMessage.FromAssistant($"answer {turn}")]);

        Trim(messages.Take(150).ToList());
        Trim(messages.Take(240).ToList());

        Serialize(Trim(messages)).ShouldBe(Serialize(Trim(messages.ToList())));
    }

    [Fact]
    public void TheStepRules_Hold_OnEveryCallOfALongConversation_TheBudgetIsMet_NoCallIsSeparatedFromItsResult_TheNewestTurnIsKept()
    {
        var random = new Random(7);
        var messages = new List<ModelMessage>();

        for (var turn = 0; turn < 120; turn++)
        {
            messages.Add(ModelMessage.FromUser($"question {turn}"));

            for (var c = 0; c < random.Next(0, 4); c++)
            {
                messages.Add(Call($"t{turn}-{c}"));
                messages.Add(ModelMessage.FromToolResult($"t{turn}-{c}", Big(random.Next(100, 9_000))));

                AssertRules(messages, turn);
            }

            messages.Add(ModelMessage.FromAssistant($"answer {turn}"));

            AssertRules(messages, turn);
        }
    }

    private static void AssertRules(List<ModelMessage> messages, int turn)
    {
        var kept = Trim(messages);

        AssistantConversationTrimmer.Size(kept).ShouldBeLessThanOrEqualTo(Budget, $"turn {turn}");
        kept[0].Role.ShouldBe(ModelRole.User);
        kept.SelectMany(m => m.ToolCalls).Select(c => c.Id).ShouldBe(kept.Where(m => m.Role == ModelRole.ToolResult).Select(m => m.ToolCallId), $"turn {turn}");
        kept.Select(m => m.Text).ShouldContain($"question {turn}", $"turn {turn}: the newest turn is never dropped");
    }

    [Fact]
    public void ALongConversationThatKeepsOverflowing_IsStillTrimmedInLinearTime()
    {
        var messages = new List<ModelMessage>();

        for (var turn = 0; turn < 3000; turn++)
        {
            messages.Add(ModelMessage.FromUser($"question {turn}"));

            for (var c = 0; c < 10; c++)
            {
                messages.Add(Call($"c{turn}-{c}"));
                messages.Add(ModelMessage.FromToolResult($"c{turn}-{c}", Big(2_000)));
            }
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var kept = Trim(messages, 20_000);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        AssistantConversationTrimmer.Size(kept).ShouldBeLessThanOrEqualTo(20_000);
    }

    [Fact]
    public void ANewestTurnThatAloneIsOverBudget_KeepsItsStartAndIsNotQuadratic()
    {
        var messages = new List<ModelMessage> { ModelMessage.FromUser("only question") };

        for (var c = 0; c < 4000; c++)
        {
            messages.Add(Call($"c{c}"));
            messages.Add(ModelMessage.FromToolResult($"c{c}", Big(4_000)));
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var kept = Trim(messages, 20_000);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
        kept[0].Text.ShouldBe("only question");
    }
}
