using Squid.Core.Services.Messaging;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.Messaging;

public class MessageMetadataTests
{
    [MessageSummary("Do the low thing.")]
    [ChangeRisk(ChangeRisk.Low)]
    private sealed class LowCommand;

    [MessageSummary("Read the thing.")]
    private sealed class ReadRequest;

    private sealed class Undeclared;

    [ChangeRisk(ChangeRisk.High)]
    private class HighBase;

    private sealed class DerivedFromHigh : HighBase;

    [Theory]
    [InlineData(typeof(LowCommand), "Do the low thing.", ChangeRisk.Low)]
    [InlineData(typeof(ReadRequest), "Read the thing.", null)]
    [InlineData(typeof(Undeclared), null, null)]
    public void ReadsTheDeclaredSummaryAndRisk(Type messageType, string expectedSummary, ChangeRisk? expectedRisk)
    {
        MessageMetadata.SummaryOf(messageType).ShouldBe(expectedSummary);
        MessageMetadata.RiskOf(messageType).ShouldBe(expectedRisk);
    }

    [HumanOnly]
    private sealed class HumanOnlyCommand;

    [InteractiveSessionOnly]
    private sealed class InteractiveOnlyCommand;

    [HumanOnly]
    [InteractiveSessionOnly]
    private class RestrictedBase;

    private sealed class DerivedFromRestricted : RestrictedBase;

    [Theory]
    [InlineData(typeof(LowCommand), false, false)]
    [InlineData(typeof(HumanOnlyCommand), true, false)]
    [InlineData(typeof(InteractiveOnlyCommand), false, true)]
    [InlineData(typeof(RestrictedBase), true, true)]
    [InlineData(typeof(DerivedFromRestricted), true, true)]
    public void ReadsWhoMaySendIt_AndASubclassStaysAsRestrictedAsItsBase(Type messageType, bool humanOnly, bool interactiveSessionOnly)
    {
        MessageMetadata.IsHumanOnly(messageType).ShouldBe(humanOnly);
        MessageMetadata.IsInteractiveSessionOnly(messageType).ShouldBe(interactiveSessionOnly);
    }

    [Fact]
    public void ADerivedMessage_DoesNotInheritItsBaseDeclarations()
    {
        MessageMetadata.RiskOf(typeof(DerivedFromHigh)).ShouldBeNull("each message declares its own tier, so a subclass is never silently classified by its base");
    }
}
