using Squid.Core.Services.Plans;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>What an operation's own checks stamped is part of a plan's state; without any stamp the fingerprint is the one of the resources alone, as before.</summary>
public class StateFingerprintTests
{
    private static readonly StampedResource[] Resources = [new(ResourceKind.Environment, 3, "a"), new(ResourceKind.Lifecycle, 4, "b")];

    [Fact]
    public void WithoutOperationStamps_TheFingerprintIsTheResourcesAlone()
    {
        StateFingerprint.Of(Resources, new Dictionary<int, string>()).ShouldBe(StateFingerprint.Of(Resources));
        StateFingerprint.Of(Resources, null).ShouldBe(StateFingerprint.Of(Resources));
    }

    [Fact]
    public void AnOperationStamp_ChangesTheFingerprint_AndAnotherStampChangesItAgain()
    {
        var first = StateFingerprint.Of(Resources, new Dictionary<int, string> { [0] = "state-1" });

        first.ShouldNotBe(StateFingerprint.Of(Resources));
        StateFingerprint.Of(Resources, new Dictionary<int, string> { [0] = "state-2" }).ShouldNotBe(first);
        StateFingerprint.Of(Resources, new Dictionary<int, string> { [1] = "state-1" }).ShouldNotBe(first, "the stamp is of one operation");
        StateFingerprint.Of(Resources, new Dictionary<int, string> { [0] = "state-1" }).ShouldBe(first);
    }
}
