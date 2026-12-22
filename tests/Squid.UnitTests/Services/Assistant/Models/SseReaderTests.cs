using System.Linq;
namespace Squid.UnitTests.Services.Assistant.Models;

public class SseReaderTests
{
    [Fact]
    public async Task EventsAreSplitAtBlankLines_WithNamesAndMultiLineData()
    {
        var events = await ModelStreamTestSupport.ReadSseAsync("event: a\ndata: one\n\n: a comment\ndata: x\ndata: y\n\ndata:no-space\n\n");

        events.Count.ShouldBe(3);
        events[0].ShouldBe(new Squid.Core.Services.Assistant.Models.SseEvent("a", "one"));
        events[1].Data.ShouldBe("x\ny");
        events[1].Event.ShouldBeNull();
        events[2].Data.ShouldBe("no-space");
    }

    [Fact]
    public async Task CrLfLineEndings_AndAFinalEventWithoutABlankLine_AreRead()
    {
        var events = await ModelStreamTestSupport.ReadSseAsync("data: 1\r\n\r\ndata: 2");

        events.Select(e => e.Data).ShouldBe(["1", "2"]);
    }
}
