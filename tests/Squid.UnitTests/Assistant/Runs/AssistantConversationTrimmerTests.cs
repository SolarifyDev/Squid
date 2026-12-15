using System.Linq;
using Squid.Api.Assistant.Runs;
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

    [Fact]
    public void WithinBudget_NothingChanges()
    {
        var messages = Turn("a", 100);

        AssistantConversationTrimmer.Trim(messages, 10_000).ShouldBeSameAs(messages);
    }

    [Fact]
    public void OverBudget_ShortensToolResultsFirst_OldestFirst_AndKeepsEveryMessage()
    {
        var messages = Turn("a", 5000).Concat(Turn("b", 5000)).ToList();
        var budget = AssistantConversationTrimmer.Size(messages) - 4000;

        var trimmed = AssistantConversationTrimmer.Trim(messages, budget);

        trimmed.Count.ShouldBe(messages.Count, "shortening never removes a message");
        trimmed[2].Text.Length.ShouldBeLessThan(5000);
        trimmed[2].Text.ShouldContain("shortened");
        trimmed[6].Text.Length.ShouldBe(5000, "the newest result is shortened last, and only when the older ones were not enough");
    }

    [Fact]
    public void ShorteningKeepsTheHeadOfTheResult_AndMarksTheCut()
    {
        var messages = new List<ModelMessage> { ModelMessage.FromUser("q"), Call("c"), ModelMessage.FromToolResult("c", "HEAD" + Big(5000)), ModelMessage.FromAssistant("a") };

        var trimmed = AssistantConversationTrimmer.Trim(messages, 1000);

        trimmed[2].Text.ShouldStartWith("HEAD");
        trimmed[2].Text.ShouldContain("more characters removed");
    }

    [Fact]
    public void WhenShorteningIsNotEnough_DropsTheOldestWholeTurns()
    {
        var messages = Turn("a", 400).Concat(Turn("b", 400)).Concat(Turn("c", 400)).ToList();
        var budget = AssistantConversationTrimmer.Size(Turn("c", 400)) + 50;

        var trimmed = AssistantConversationTrimmer.Trim(messages, budget);

        trimmed.Select(m => m.Text).ShouldNotContain("question a");
        trimmed.Select(m => m.Text).ShouldNotContain("question b");
        trimmed[0].Text.ShouldBe("question c");
        trimmed[0].Role.ShouldBe(ModelRole.User, "a conversation always starts with a user message");
    }

    [Fact]
    public void ACallIsNeverSeparatedFromItsResult_WhateverTheBudget()
    {
        var messages = Turn("a", 3000).Concat(Turn("b", 3000)).Concat(Turn("c", 3000)).Concat(Turn("d", 3000)).ToList();

        for (var budget = 0; budget <= AssistantConversationTrimmer.Size(messages); budget += 137)
        {
            var trimmed = AssistantConversationTrimmer.Trim(messages, budget);
            var calls = trimmed.SelectMany(m => m.ToolCalls).Select(c => c.Id).ToList();
            var results = trimmed.Where(m => m.Role == ModelRole.ToolResult).Select(m => m.ToolCallId).ToList();

            calls.ShouldBe(results, $"budget {budget}: every call kept has its result, and every result its call");
            trimmed[0].Role.ShouldBe(ModelRole.User);
        }
    }

    [Fact]
    public void TheNewestTurn_IsNeverDropped_EvenWhenItAloneIsOverBudget()
    {
        var messages = Turn("a", 500).Concat(Turn("b", 9000)).ToList();

        var trimmed = AssistantConversationTrimmer.Trim(messages, 10);

        trimmed.Select(m => m.Text).ShouldContain("question b");
        trimmed.Select(m => m.Text).ShouldContain("answer b");
        trimmed.Select(m => m.Text).ShouldNotContain("question a");
    }

    [Fact]
    public void TheSavedMessages_AreNeverChanged()
    {
        var messages = Turn("a", 5000).Concat(Turn("b", 5000)).ToList();
        var before = messages.Select(m => m.Text).ToList();

        AssistantConversationTrimmer.Trim(messages, 100);

        messages.Select(m => m.Text).ShouldBe(before);
    }

    [Fact]
    public void TheBudget_IsDerivedFromTheSettingsAnswerLimit()
    {
        AssistantConversationTrimmer.BudgetCharsFor(new AssistantModelLimits { MaxOutputTokensPerTurn = 1000 }).ShouldBe(1000 * AssistantConversationTrimmer.TokensPerOutputToken * AssistantConversationTrimmer.CharsPerToken);
        AssistantConversationTrimmer.BudgetCharsFor(new AssistantModelLimits { MaxOutputTokensPerTurn = 2000 }).ShouldBeGreaterThan(AssistantConversationTrimmer.BudgetCharsFor(new AssistantModelLimits { MaxOutputTokensPerTurn = 1000 }));
    }
}
