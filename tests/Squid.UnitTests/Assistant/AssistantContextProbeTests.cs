using System.Linq;
using Squid.Api.Assistant;
using Squid.Api.Mcp;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Spaces;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Spaces;

namespace Squid.UnitTests.Assistant;

public class AssistantContextProbeTests
{
    private readonly Mock<ICurrentUser> _user = new();
    private readonly Mock<ISpaceService> _spaces = new();
    private readonly Mock<ISpaceMembershipResolver> _membership = new();
    private readonly Mock<IAssistantToolExecutor> _executor = new();

    public AssistantContextProbeTests()
    {
        _user.Setup(u => u.Id).Returns(5);
        _spaces.Setup(s => s.GetAllAsync(It.IsAny<CancellationToken>())).ReturnsAsync([new SpaceDto { Id = 1 }, new SpaceDto { Id = 2 }, new SpaceDto { Id = 3 }]);
        _membership.Setup(m => m.GetMemberSpaceIdsAsync(5, It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<int> { 3, 2 });
        _executor.Setup(e => e.ExecuteAsync(It.IsAny<AssistantToolCall>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantToolResult("the context", false, null));
    }

    private AssistantContextProbe Probe() => new(_user.Object, _spaces.Object, _membership.Object, _executor.Object);

    [Fact]
    public async Task ReadsTheContextTool_AsTheCaller_InTheLowestSpaceTheyAreAMemberOf()
    {
        var read = await Probe().ReadAsync(CancellationToken.None);

        read.Succeeded.ShouldBeTrue();
        read.Text.ShouldBe("the context");
        _executor.Verify(e => e.ExecuteAsync(new AssistantToolCall(5, 2, McpTools.GetContext, null), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ACallerInNoSpace_GetsAReason_AndNothingRuns()
    {
        _membership.Setup(m => m.GetMemberSpaceIdsAsync(5, It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<int>());

        var read = await Probe().ReadAsync(CancellationToken.None);

        read.Succeeded.ShouldBeFalse();
        read.Reason.ShouldContain("not a member of any space");
        _executor.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AToolThatAnswersWithAnError_IsAFailedRead_WithItsShortenedText()
    {
        _executor.Setup(e => e.ExecuteAsync(It.IsAny<AssistantToolCall>(), It.IsAny<CancellationToken>())).ReturnsAsync(new AssistantToolResult(new string('e', 2000), true, null));

        var read = await Probe().ReadAsync(CancellationToken.None);

        read.Succeeded.ShouldBeFalse();
        read.Reason.Length.ShouldBeLessThan(500);
    }

    [Fact]
    public async Task AnExecutorThatThrows_IsAFailedRead_WithAFixedSentence_NeverTheExceptionsText()
    {
        _executor.Setup(e => e.ExecuteAsync(It.IsAny<AssistantToolCall>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("internal detail"));

        var read = await Probe().ReadAsync(CancellationToken.None);

        read.Succeeded.ShouldBeFalse();
        read.Reason.ShouldNotContain("internal detail");
    }

    [Fact]
    public async Task AnUnidentifiedCaller_IsAFailedRead()
    {
        _user.Setup(u => u.Id).Returns((int?)null);

        (await Probe().ReadAsync(CancellationToken.None)).Succeeded.ShouldBeFalse();
    }
}
