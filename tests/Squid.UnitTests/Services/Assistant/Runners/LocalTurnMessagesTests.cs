using System.Linq;
using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Enums.Assistant;

namespace Squid.UnitTests.Services.Assistant.Runners;

/// <summary>A local attempt's turn is stored in the order it happened, from the server's own record: the text before a call, the call, its answer, then the next text.</summary>
public class LocalTurnMessagesTests
{
    private static LocalToolCall Call(string id, int textSeq, string result = "ok", bool isError = false, string awaiting = null) => new(id, "squid_call_read", "{}", result, isError, awaiting, textSeq);

    private static LocalTurn Turn(LocalTextPiece[] pieces, params LocalToolCall[] calls) => new(pieces, calls);

    private static string Shape(IEnumerable<Squid.Message.Models.Assistant.ModelMessage> messages) => string.Join(" | ", messages.Select(m => m.Role switch
    {
        ModelRole.Assistant => $"assistant:{m.Text ?? "-"}[{string.Join(",", m.ToolCalls.Select(c => c.Id))}]",
        ModelRole.ToolResult => $"tool:{m.ToolCallId}={m.Text}",
        _ => "user"
    }));

    [Fact]
    public void TextAndCalls_AreStoredInTheOrderTheyHappened_NotAllTextGluedTogetherInFrontOfAllResults()
    {
        var turn = Turn([new(1, "Let me look. "), new(2, "There are 3 projects.")], Call("a", textSeq: 1, "3 projects"));

        Shape(LocalTurnMessages.Build(turn)).ShouldBe("assistant:Let me look. [a] | tool:a=3 projects | assistant:There are 3 projects.[]");
    }

    [Fact]
    public void ManyRoundsOfTextAndCalls_KeepTheirOrder()
    {
        var turn = Turn([new(1, "One. "), new(3, "Two. "), new(4, "Three.")], Call("a", 1), Call("b", 3, "second"), Call("c", 3, "third"));

        Shape(LocalTurnMessages.Build(turn)).ShouldBe("assistant:One. [a] | tool:a=ok | assistant:Two. [b,c] | tool:b=second | tool:c=third | assistant:Three.[]");
    }

    [Fact]
    public void CallsWithNoTextBetweenThem_AreOneAssistantMessage_AndATurnThatStartsWithACallHasNoText()
    {
        var turn = Turn([], Call("a", 0), Call("b", 0));

        Shape(LocalTurnMessages.Build(turn)).ShouldBe("assistant:-[a,b] | tool:a=ok | tool:b=ok");
    }

    [Fact]
    public void ATurnWithNoCalls_IsItsText_AndAnEmptyTurnIsNothing()
    {
        Shape(LocalTurnMessages.Build(Turn([new(1, "Hello "), new(2, "there")]))).ShouldBe("assistant:Hello there[]");
        LocalTurnMessages.Build(Turn([])).ShouldBeEmpty();
    }

    [Fact]
    public void TheCallThatWaitsForAPerson_IsAnsweredWithThePlaceholder_ThePlaceholderOnlyForThatCall()
    {
        var turn = Turn([new(1, "Applying.")], Call("p", 1, "preview"), Call("w", 1, "Nothing changed.", true, "plan-1"));

        Shape(LocalTurnMessages.Build(turn, "w", "WAITING")).ShouldBe("assistant:Applying.[p,w] | tool:p=preview | tool:w=WAITING");
        Shape(LocalTurnMessages.Build(turn)).ShouldBe("assistant:Applying.[p,w] | tool:p=preview | tool:w=Nothing changed.");
    }

    [Fact]
    public void ACallThatNeverAnswered_IsAnErrorThatSaysSo()
    {
        var messages = LocalTurnMessages.Build(Turn([new(1, "x")], new LocalToolCall("a", "t", "{}", null, false, null, 1)));

        messages[1].IsError.ShouldBeTrue();
        messages[1].Text.ShouldBe(LocalTurnMessages.UnfinishedToolText);
    }

    [Fact]
    public void PiecesOutOfOrder_AreReadInTheirSequence()
    {
        Shape(LocalTurnMessages.Build(Turn([new(2, "world"), new(1, "Hello ")]))).ShouldBe("assistant:Hello world[]");
    }
}
