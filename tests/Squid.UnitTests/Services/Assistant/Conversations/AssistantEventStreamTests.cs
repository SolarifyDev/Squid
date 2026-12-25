using System.Linq;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Assistant.Conversations.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Conversations;

public class AssistantEventStreamTests
{
    private readonly Mock<IAssistantConversationStore> _store = new();
    private readonly Mock<ICurrentUser> _user = new();
    private readonly Mock<ISpaceMembershipResolver> _membership = new();
    private readonly Guid _conversation = Guid.NewGuid();
    private readonly Guid _run = Guid.NewGuid();
    private AssistantRunStatus _status = AssistantRunStatus.Running;

    public AssistantEventStreamTests()
    {
        _user.Setup(u => u.Id).Returns(5);
        _membership.Setup(m => m.IsMemberAsync(5, 7, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _store.Setup(s => s.FindAsync(_conversation, 5, It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantConversationDto { Id = _conversation, SpaceId = 7 });
        _store.Setup(s => s.FindRunAsync(_conversation, _run, It.IsAny<CancellationToken>())).ReturnsAsync(() => new AssistantRunDto { Id = _run, Status = _status });
    }

    private static AssistantEventDto Event(long seq, string kind = AssistantEventKinds.TextDelta) => new() { Seq = seq, Kind = kind, PayloadJson = "{}" };

    private AssistantEventStream Stream(TimeSpan? recheck = null) => new(_store.Object, _user.Object, _membership.Object, recheck ?? AssistantEventStream.MembershipRecheckInterval);

    private Task<List<AssistantEventDto>> ReadAsync(long after = 0, CancellationToken ct = default) => Stream().StreamAsync(_conversation, _run, after, ct).ToListAsync(ct).AsTask();

    [Fact]
    public async Task Streams_EventsInOrder_AndEndsAfterTheFinalEvent_WithoutWaiting()
    {
        _store.Setup(s => s.ListEventsAsync(_run, 0, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([Event(1), Event(2), Event(3, AssistantEventKinds.RunFinished), Event(4)]);

        var events = await ReadAsync();

        events.Select(e => e.Seq).ShouldBe([1L, 2L, 3L], "nothing after run.finished is sent");
    }

    [Fact]
    public async Task Streams_FromTheCursor_AcrossReads_AsEventsAreWritten()
    {
        var reads = 0;

        _store.Setup(s => s.ListEventsAsync(_run, 7, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => { reads++; return [Event(8)]; });
        _store.Setup(s => s.ListEventsAsync(_run, 8, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([Event(9, AssistantEventKinds.RunFinished)]);

        (await ReadAsync(after: 7)).Select(e => e.Seq).ShouldBe([8L, 9L]);
        reads.ShouldBe(1);
    }

    [Fact]
    public async Task ARunThatEndedLongAgo_WithNoMoreEvents_EndsTheStream_InsteadOfWaitingForever()
    {
        _status = AssistantRunStatus.Completed;
        _store.Setup(s => s.ListEventsAsync(_run, 50, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        (await ReadAsync(after: 50)).ShouldBeEmpty();
    }

    [Fact]
    public async Task AnEndReadBeforeTheEvents_NeverHidesTheFinalEvent()
    {
        // The run ends between the two reads: the status says ended, and the events read after it include the final one.
        _status = AssistantRunStatus.Completed;
        _store.Setup(s => s.ListEventsAsync(_run, 0, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([Event(1, AssistantEventKinds.RunFinished)]);

        (await ReadAsync()).Single().Kind.ShouldBe(AssistantEventKinds.RunFinished);
    }

    [Fact]
    public async Task AClientThatLeaves_EndsTheStreamWithoutAnError()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        _store.Setup(s => s.ListEventsAsync(_run, 0, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        await Should.ThrowAsync<OperationCanceledException>(() => ReadAsync(ct: cts.Token));
    }

    [Fact]
    public async Task ARunInSomeoneElsesConversation_IsNotFound_BeforeAnyEvent()
    {
        _user.Setup(u => u.Id).Returns(6);

        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => ReadAsync());
        _store.Verify(s => s.ListEventsAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnknownRun_IsNotFound()
    {
        _store.Setup(s => s.FindRunAsync(_conversation, _run, It.IsAny<CancellationToken>())).ReturnsAsync((AssistantRunDto)null);

        await Should.ThrowAsync<AssistantRunNotFoundException>(() => ReadAsync());
    }

    [Theory]
    [InlineData(AssistantRunStatus.AwaitingApproval, 2000)]
    [InlineData(AssistantRunStatus.Running, 500)]
    [InlineData(AssistantRunStatus.Queued, 500)]
    public void ThePollIntervalIsLonger_OnlyWhileTheRunWaitsForAnApproval(AssistantRunStatus status, int milliseconds)
    {
        AssistantEventStream.PollIntervalFor(status).ShouldBe(TimeSpan.FromMilliseconds(milliseconds));
    }

    [Fact]
    public async Task AWaitingRun_KeepsTheStreamOpen_AndDeliversTheEventsWrittenAfterTheDecision()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        _status = AssistantRunStatus.AwaitingApproval;
        _store.Setup(s => s.ListEventsAsync(_run, 0, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => [Event(1, AssistantEventKinds.ApprovalRequested)]);
        _store.SetupSequence(s => s.ListEventsAsync(_run, 1, It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([Event(2, AssistantEventKinds.ApprovalDecided), Event(3, AssistantEventKinds.RunFinished)]);

        (await ReadAsync(ct: cts.Token)).Select(e => e.Kind).ShouldBe([AssistantEventKinds.ApprovalRequested, AssistantEventKinds.ApprovalDecided, AssistantEventKinds.RunFinished]);
    }

    [Fact]
    public async Task AnOwnerWhoLostTheSpace_FindsTheRunNotFound_BeforeAnythingIsRead()
    {
        _membership.Setup(m => m.IsMemberAsync(5, 7, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Should.ThrowAsync<AssistantConversationNotFoundException>(() => ReadAsync());

        _store.Verify(s => s.ListEventsAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AStreamAlreadyOpen_EndsWhenTheOwnerLosesTheSpace_AtTheNextRecheck()
    {
        var reads = 0;

        _store.Setup(s => s.ListEventsAsync(_run, It.IsAny<long>(), It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => [Event(++reads)]);
        _membership.SetupSequence(m => m.IsMemberAsync(5, 7, It.IsAny<CancellationToken>())).ReturnsAsync(true).ReturnsAsync(true).ReturnsAsync(false);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var events = await Stream(TimeSpan.Zero).StreamAsync(_conversation, _run, 0, cts.Token).ToListAsync(cts.Token);

        events.Count.ShouldBeLessThan(5, "the stream ended by itself, not by the client leaving");
        cts.IsCancellationRequested.ShouldBeFalse();
    }

    [Fact]
    public void TheRecheck_IsAboutEveryThirtySeconds()
    {
        AssistantEventStream.MembershipRecheckInterval.ShouldBe(TimeSpan.FromSeconds(30));
    }
}
