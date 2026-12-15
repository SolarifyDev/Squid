using Squid.Core.Persistence.Db;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Plans.Approvals;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.Services.Assistant.Writes;

/// <summary>Who asked for a plan a person is to approve; the key-name branch reads the database and is covered by the integration tests.</summary>
public class PlanApprovalRequestersTests
{
    [Fact]
    public async Task TheAssistant_IsLabelledAsTheAssistant_WhateverKeyIsAround()
    {
        var requester = await Of(CallerOrigin.Assistant).CurrentAsync(5, CancellationToken.None);

        requester.Origin.ShouldBe(CallerOrigin.Assistant);
        requester.Label.ShouldBe("Squid assistant");
    }

    [Theory]
    [InlineData(CallerOrigin.None)]
    [InlineData(CallerOrigin.Mcp)]
    public async Task ACallWithoutAKey_HasNoLabel(CallerOrigin origin)
    {
        var requester = await Of(origin).CurrentAsync(null, CancellationToken.None);

        requester.Origin.ShouldBe(origin);
        requester.Label.ShouldBeNull();
    }

    private static PlanApprovalRequesters Of(CallerOrigin origin)
    {
        var accessor = new Mock<ICallerOriginAccessor>();
        accessor.SetupGet(a => a.Current).Returns(origin);

        return new PlanApprovalRequesters(accessor.Object, Mock.Of<IRepository>());
    }
}
