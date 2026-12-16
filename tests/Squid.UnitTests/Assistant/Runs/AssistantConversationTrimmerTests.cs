using System.Diagnostics;
using System.Linq;
using Squid.Api.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Assistant.Runs;

public class AssistantConversationTrimmerTests
{
    private static string Big(int n) => new('x', n);

    private static ModelMessage Call(string id, string name = "squid_list_projects") => ModelMessage.FromAssistant(null, [new ModelToolCall(id, name, "{}")]);

    // A turn: a user message, an assistant message with a call, its result, and the final answer.
    private static List<ModelMessage> Turn(string tag, int resultChars) =>
    [
        ModelMessage.FromUser($"question {tag}"),
        Call($"call-{tag}"),
        ModelMessage.FromToolResult($"call-{tag}", Big(resultChars)),
        ModelMessage.FromAssistant($"answer {tag}")
    ];

    private static IReadOnlyList<ModelMessage> Trim(IReadOnlyList<ModelMessage> messages, int budget) => AssistantConversationTrimmer.Trim(messages, budget, CancellationToken.None);

    [Fact]
    public void WithinBudget_NothingChanges()
    {
        var messages = Turn("a", 100);

        Trim(messages, 10_000).ShouldBeSameAs(messages);
    }

    [Fact]
    public void OverBudget_ShortensToolResultsFirst_OldestFirst_AndKeepsEveryMessage()
    {
        var messages = Turn("a", 5000).Concat(Turn("b", 5000)).Concat(Turn("c", 5000)).ToList();
        var budget = AssistantConversationTrimmer.Size(messages) - 100;

        var trimmed = Trim(messages, budget);

        trimmed.Count.ShouldBe(messages.Count, "shortening never removes a message");
        trimmed[2].Text.Length.ShouldBeLessThan(5000);
        trimmed[2].Text.ShouldContain("shortened");
        trimmed[6].Text.Length.ShouldBe(5000, "the oldest result alone brings the step down to its target (three quarters of the budget), so the newer ones are left whole");
        trimmed[10].Text.Length.ShouldBe(5000);
    }

    [Fact]
    public void ShorteningKeepsTheHeadOfTheResult_AndMarksTheCut()
    {
        var messages = new List<ModelMessage> { ModelMessage.FromUser("q"), Call("c"), ModelMessage.FromToolResult("c", "HEAD" + Big(5000)), ModelMessage.FromAssistant("a") };

        var trimmed = Trim(messages, 400);

        trimmed[2].Text.ShouldStartWith("HEAD");
        trimmed[2].Text.ShouldContain("more characters removed");
    }

    [Fact]
    public void ShorteningNeverMakesAResultLonger_WhateverItsLength()
    {
        for (var length = 400; length <= 700; length += 7)
        {
            var messages = new List<ModelMessage> { ModelMessage.FromUser("q"), Call("c"), ModelMessage.FromToolResult("c", Big(length)), ModelMessage.FromAssistant("a") };

            Trim(messages, 10)[2].Text.Length.ShouldBeLessThanOrEqualTo(length, $"a result of {length} characters");
        }
    }

    [Fact]
    public void WhenShorteningIsNotEnough_DropsTheOldestWholeTurns()
    {
        var messages = Turn("a", 400).Concat(Turn("b", 400)).Concat(Turn("c", 400)).ToList();
        var budget = AssistantConversationTrimmer.Size(Turn("c", 400)) + 15;

        var trimmed = Trim(messages, budget);

        trimmed.Select(m => m.Text).ShouldNotContain("question a");
        trimmed.Select(m => m.Text).ShouldNotContain("question b");
        trimmed[0].Text.ShouldBe("question c");
        trimmed[0].Role.ShouldBe(ModelRole.User, "a conversation always starts with a user message");
    }

    [Fact]
    public void ACallIsNeverSeparatedFromItsResult_WhateverTheBudget()
    {
        var messages = Turn("a", 3000).Concat(Turn("b", 3000)).Concat(Turn("c", 3000)).Concat(Turn("d", 3000)).ToList();

        for (var budget = 0; budget <= AssistantConversationTrimmer.Size(messages); budget += 37)
        {
            var trimmed = Trim(messages, budget);
            var calls = trimmed.SelectMany(m => m.ToolCalls).Select(c => c.Id).ToList();
            var results = trimmed.Where(m => m.Role == ModelRole.ToolResult).Select(m => m.ToolCallId).ToList();

            calls.ShouldBe(results, $"budget {budget}: every call kept has its result, and every result its call");
            trimmed[0].Role.ShouldBe(ModelRole.User);
        }
    }

    [Fact]
    public void TheNewestTurn_IsNeverDropped_EvenWhenItAloneIsOverBudget_ItsToolResultsAreShortenedFurtherInstead()
    {
        var messages = Turn("a", 500).Concat(Turn("b", 9000)).ToList();

        var trimmed = Trim(messages, 10);

        trimmed.Select(m => m.Text).ShouldContain("question b");
        trimmed.Select(m => m.Text).ShouldContain("answer b");
        trimmed.Select(m => m.Text).ShouldNotContain("question a");
        trimmed.Single(m => m.Role == ModelRole.ToolResult).Text.ShouldContain("removed to fit the conversation", customMessage: "nothing else of the newest turn can shrink, so its result goes down to a marker");
    }

    [Fact]
    public void TheNewestTurnsResults_AreShortenedToAShortHeadFirst_BeforeTheyAreRemoved()
    {
        var results = Enumerable.Range(0, 20).Select(i => ModelMessage.FromToolResult($"c{i}", "HEAD" + Big(4000))).ToList();
        var messages = new List<ModelMessage> { ModelMessage.FromUser("q"), ModelMessage.FromAssistant(null, Enumerable.Range(0, 20).Select(i => new ModelToolCall($"c{i}", "squid_list_projects", "{}")).ToList()) };

        messages.AddRange(results);

        var fitsWithAShortHead = AssistantConversationTrimmer.Size(messages.Take(2)) + 20 * 50;
        var trimmed = Trim(messages, fitsWithAShortHead);

        trimmed.Where(m => m.Role == ModelRole.ToolResult).ShouldAllBe(m => m.Text.StartsWith("HEAD") && m.Text.Length < 300, "a short head is enough, so nothing is removed outright");
        AssistantConversationTrimmer.Size(trimmed).ShouldBeLessThanOrEqualTo(fitsWithAShortHead);
    }

    [Theory]
    [InlineData(1, 200)]
    [InlineData(7, 3000)]
    [InlineData(23, 600)]
    public void TheBudgetIsAlwaysMet_ExceptByWhatTheNewestTurnCannotShrink(int seed, int budget)
    {
        var random = new Random(seed);
        var messages = new List<ModelMessage>();

        for (var turn = 0; turn < 12; turn++)
        {
            messages.Add(ModelMessage.FromUser($"question {turn}"));

            for (var call = 0; call < random.Next(0, 5); call++)
            {
                messages.Add(Call($"c{turn}-{call}"));
                messages.Add(ModelMessage.FromToolResult($"c{turn}-{call}", Big(random.Next(10, 20_000))));
            }

            messages.Add(ModelMessage.FromAssistant($"answer {turn}"));
        }

        var trimmed = Trim(messages, budget);

        if (AssistantConversationTrimmer.Size(trimmed) <= budget) return;

        trimmed.Count(m => m.Role == ModelRole.User).ShouldBe(1, "only the newest turn may be over budget");
        trimmed.Where(m => m.Role == ModelRole.ToolResult).ShouldAllBe(m => m.Text.StartsWith("[removed to fit"), "and only once every result it holds is down to a marker");
    }

    [Fact]
    public void ALongConversation_IsTrimmedInLinearTime()
    {
        var messages = new List<ModelMessage>();

        for (var turn = 0; turn < 4000; turn++)
        {
            messages.Add(ModelMessage.FromUser($"question {turn}"));

            for (var call = 0; call < 10; call++)
            {
                messages.Add(Call($"c{turn}-{call}"));
                messages.Add(ModelMessage.FromToolResult($"c{turn}-{call}", Big(2000)));
            }
        }

        var clock = Stopwatch.StartNew();
        var trimmed = Trim(messages, 20_000);

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5), "40,000 tool results took 50 seconds when the total was recomputed for every message");
        AssistantConversationTrimmer.Size(trimmed).ShouldBeLessThanOrEqualTo(20_000);
    }

    [Fact]
    public void ACancelledTrim_StopsInsteadOfWorkingThroughTheConversation()
    {
        var messages = Turn("a", 5000).Concat(Turn("b", 5000)).ToList();
        using var cts = new CancellationTokenSource();

        cts.Cancel();

        Should.Throw<OperationCanceledException>(() => AssistantConversationTrimmer.Trim(messages, 100, cts.Token));
    }

    [Fact]
    public void TheSavedMessages_AreNeverChanged()
    {
        var messages = Turn("a", 5000).Concat(Turn("b", 5000)).ToList();
        var before = messages.Select(m => m.Text).ToList();

        Trim(messages, 100);

        messages.Select(m => m.Text).ShouldBe(before);
    }

    [Fact]
    public void TokensAreEstimatedFromTheCharacters_FourToATokenForEnglish_AboutOneEachForChinese()
    {
        AssistantConversationTrimmer.EstimateTokens(null).ShouldBe(0);
        AssistantConversationTrimmer.EstimateTokens("").ShouldBe(0);
        AssistantConversationTrimmer.EstimateTokens(new string('a', 400)).ShouldBe(100);
        AssistantConversationTrimmer.EstimateTokens(new string('你', 400)).ShouldBe(400);
        AssistantConversationTrimmer.EstimateTokens(new string('a', 40) + new string('你', 10)).ShouldBe(20);
    }

    [Fact]
    public void AChineseConversation_IsCutMoreThanAnEnglishOneOfTheSameLength()
    {
        var english = Turn("a", 8000).Concat(Turn("b", 8000)).ToList();
        var chinese = english.Select(m => m.Role == ModelRole.ToolResult ? m with { Text = new string('你', 8000) } : m).ToList();
        var budget = AssistantConversationTrimmer.Size(english) - 100;

        var trimmedEnglish = Trim(english, budget);
        var trimmedChinese = Trim(chinese, budget);

        trimmedEnglish[2].Text.ShouldContain("shortened");
        trimmedEnglish[6].Text.Length.ShouldBe(8000, "the English conversation is one shortening over its budget");
        trimmedChinese[2].Text.ShouldContain("shortened"); // the same number of Chinese characters is four times the tokens, so both results go
        trimmedChinese[6].Text.ShouldContain("shortened", Case.Sensitive);
    }

    [Fact]
    public void TheBudget_IsTheContextWindowLessTheMarginTheAnswerAndWhatEveryCallCarries()
    {
        var limits = AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { ContextWindowTokens = 100_000, MaxOutputTokens = 4_000 });

        AssistantConversationTrimmer.BudgetTokensFor(limits, 0).ShouldBe(100_000 * 90 / 100 - 4_000);
        AssistantConversationTrimmer.BudgetTokensFor(limits, 3_000).ShouldBe(100_000 * 90 / 100 - 4_000 - 3_000, "the system prompt and the tool definitions come off the top");
    }

    [Fact]
    public void TheBudget_DoesNotFollowTheOutputLimitUp_ButTheOutputLimitTakesRoomFromIt()
    {
        var unset = AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { ContextWindowTokens = 128_000 });
        var small = AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { ContextWindowTokens = 128_000, MaxOutputTokens = 1_000 });
        var large = AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { ContextWindowTokens = 128_000, MaxOutputTokens = 32_000 });

        AssistantConversationTrimmer.BudgetTokensFor(unset, 0).ShouldBe(128_000 * 90 / 100 - AssistantConversationTrimmer.DefaultAnswerReserveTokens);
        AssistantConversationTrimmer.BudgetTokensFor(small, 0).ShouldBeGreaterThan(AssistantConversationTrimmer.BudgetTokensFor(large, 0));
        AssistantConversationTrimmer.BudgetTokensFor(AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { ContextWindowTokens = 256_000 }), 0).ShouldBeGreaterThan(AssistantConversationTrimmer.BudgetTokensFor(unset, 0), "a larger window means a larger budget");
    }

    [Fact]
    public void TheBudget_NeverFallsBelowItsFloor_EvenForTheSmallestWindowAndALargeToolList()
    {
        var limits = AssistantModelOptionCatalog.Resolve(new AssistantModelOptions { ContextWindowTokens = 8_000, MaxOutputTokens = 200_000 });

        AssistantConversationTrimmer.BudgetTokensFor(limits, 50_000).ShouldBe(AssistantConversationTrimmer.MinBudgetTokens);
    }
}
