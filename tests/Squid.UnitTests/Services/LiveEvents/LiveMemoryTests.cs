using System.Linq;
using System.Text.Json.Nodes;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Models.LiveEvents;

namespace Squid.UnitTests.Services.LiveEvents;

/// <summary>What a server remembers of a followed piece of work: a reading becomes only what changed since the one before, and a reader who joins gets everything, or just the lines after its cursor.</summary>
public class LiveMemoryTests
{
    private readonly LiveMemory _memory = new(lineLimit: 5);

    [Fact]
    public void TheSnapshot_HasTheStateTheItemsByPartAndTheLastLines()
    {
        _memory.Apply(Reading("Executing", [Step(1, "Running"), Output(9, 8080)], Lines(1, 2, 3)));

        var snapshot = _memory.Snapshot(after: null, tail: 2);

        snapshot.Name.ShouldBe(LiveEventNames.Snapshot);
        snapshot.Cursor.ShouldBe(3);
        Json(snapshot).ToJsonString().ShouldBe("""{"resumed":false,"state":{"state":"Executing"},"steps":[{"id":1,"status":"Running"}],"outputs":[{"id":9,"port":8080}],"lines":[{"sequenceNumber":2},{"sequenceNumber":3}]}""");
    }

    [Fact]
    public void AChange_HasOnlyWhatChanged()
    {
        _memory.Apply(Reading("Executing", [Step(1, "Running"), Step(2, "Running")], Lines(1)));

        var change = _memory.Apply(Reading("Executing", [Step(1, "Success"), Step(2, "Running"), Step(3, "Running")], Lines(2)));

        change.Name.ShouldBe(LiveEventNames.Change);
        change.Cursor.ShouldBe(2);
        Json(change).ToJsonString().ShouldBe("""{"steps":[{"id":1,"status":"Success"},{"id":3,"status":"Running"}],"lines":[{"sequenceNumber":2}]}""");
    }

    [Fact]
    public void AStateChange_IsAChange_AndKeepsTheCursor()
    {
        _memory.Apply(Reading("Executing", [], Lines(4)));

        var change = _memory.Apply(Reading("Paused", [], []));

        Json(change).ToJsonString().ShouldBe("""{"state":{"state":"Paused"}}""");
        change.Cursor.ShouldBe(4);
    }

    [Fact]
    public void TheSameReadingAgain_IsNoChange()
    {
        _memory.Apply(Reading("Executing", [Step(1, "Running")], Lines(1)));

        _memory.Apply(Reading("Executing", [Step(1, "Running")], Lines(1))).ShouldBeNull();
    }

    [Fact]
    public void Finished_AlwaysCarriesTheState_EvenWhenNothingElseChanged()
    {
        _memory.Apply(Reading("Success", [], Lines(1)));

        var finished = _memory.Apply(Reading("Success", [], []) with { Finished = true });

        finished.Name.ShouldBe(LiveEventNames.Finished);
        finished.Cursor.ShouldBe(1);
        Json(finished).ToJsonString().ShouldBe("""{"state":{"state":"Success"}}""");
    }

    [Theory]
    [InlineData(3L, null, true, "4,5")]         // the lines after the cursor
    [InlineData(5L, null, true, "")]            // nothing new
    [InlineData(9L, null, false, "1,2,3,4,5")]  // a number the work has not reached is no cursor of it: start over
    [InlineData(3L, 2, true, "4,5")]            // exactly as many as the reader takes
    [InlineData(2L, 2, false, "4,5")]           // more than the reader takes: start over with the last ones
    [InlineData(null, 2, false, "4,5")]         // a new reader
    [InlineData(null, 0, false, "")]            // a reader that wants no lines
    public void ASnapshot_ContinuesFromTheCursor_WhenThatIsNoMoreThanTheReaderTakes(long? after, int? tail, bool resumed, string expected)
    {
        _memory.Apply(Reading("Executing", [], Lines(1, 2, 3, 4, 5)));

        var snapshot = Json(_memory.Snapshot(after, tail));

        snapshot["resumed"].GetValue<bool>().ShouldBe(resumed);
        SequencesOf(snapshot).ShouldBe(expected);
    }

    [Fact]
    public void OnlyTheLastLinesAreRemembered_AndACursorBeforeThemIsNoContinuation()
    {
        _memory.Apply(Reading("Executing", [], Lines(1, 2, 3)));
        _memory.HasForgottenLinesAfter(0).ShouldBeFalse("the whole log is remembered");

        _memory.Apply(Reading("Executing", [], Lines(4, 5, 6, 7)));

        SequencesOf(Json(_memory.Snapshot(null, 100))).ShouldBe("3,4,5,6,7");
        _memory.HasForgottenLinesAfter(2).ShouldBeFalse("every line after 2 is remembered");
        _memory.HasForgottenLinesAfter(1).ShouldBeTrue("line 2 is not remembered any more");
        Json(_memory.Snapshot(after: 1, tail: null))["resumed"].GetValue<bool>().ShouldBeFalse("a gap is never presented as a continuation");
    }

    [Fact]
    public void AFirstReadingAsLongAsTheMemory_MayHaveLinesBeforeIt()
    {
        _memory.Apply(Reading("Executing", [], Lines(3, 4, 5, 6, 7)));

        _memory.HasForgottenLinesAfter(2).ShouldBeFalse();
        _memory.HasForgottenLinesAfter(0).ShouldBeTrue();
    }

    [Fact]
    public void ALineStoredLateWithALowerNumber_IsStillSent_Once_AndTheCursorDoesNotGoBack()
    {
        _memory.Apply(Reading("Executing", [], [Line(1, 101), Line(2, 102), Line(4, 104)]));

        var late = _memory.Apply(Reading("Executing", [], [Line(1, 101), Line(2, 102), Line(3, 110), Line(4, 104)]));
        var again = _memory.Apply(Reading("Executing", [], [Line(1, 101), Line(2, 102), Line(3, 110), Line(4, 104)]));

        SequencesOf(Json(late)).ShouldBe("3");
        late.Cursor.ShouldBe(4);
        again.ShouldBeNull();
        SequencesOf(Json(_memory.Snapshot(null, 100))).ShouldBe("1,2,3,4");
    }

    [Fact]
    public void AnItemThatIsGone_IsNotInTheNextSnapshot()
    {
        _memory.Apply(Reading("Executing", [Step(1, "Running"), Step(2, "Running")], []));
        _memory.Apply(Reading("Executing", [Step(2, "Running")], []));

        Json(_memory.Snapshot(null, 10))["steps"].AsArray().Count.ShouldBe(1);
    }

    private static LiveReading Reading(string state, IReadOnlyList<LiveItem> items, IReadOnlyList<LiveLine> lines) => new(new { State = state }, items, lines, false);

    private static LiveItem Step(long id, string status) => new("steps", id, new { Id = id, Status = status });

    private static LiveItem Output(long id, int port) => new("outputs", id, new { Id = id, Port = port });

    private static List<LiveLine> Lines(params long[] sequences) => sequences.Select(s => Line(s, 100 + s)).ToList();

    private static LiveLine Line(long sequence, long id) => new(sequence, id, new { SequenceNumber = sequence });

    private static JsonNode Json(LiveEvent ev) => JsonNode.Parse(ev.Data.Span);

    private static string SequencesOf(JsonNode data) => string.Join(",", (data["lines"]?.AsArray() ?? []).Select(l => l["sequenceNumber"].GetValue<long>()));
}
