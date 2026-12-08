using System.Text.Json;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Mcp;

public class McpSecretStateCodecTests
{
    private static readonly McpSecretStateCodec Codec = new(McpTestHost.JwtKeySetting("secret-state-tests"));

    private static readonly McpRequestStateCaller Caller = new(7, 12);

    private static readonly string Digest = McpSecretStateCodec.ArgumentsDigest("squid_preview_plan", new Dictionary<string, JsonElement> { ["spaceId"] = JsonSerializer.SerializeToElement(1) });

    [Fact]
    public void ASealedState_OpensForTheSameCallerAndToolCall()
    {
        var state = Codec.Seal(Payload());

        state.ShouldStartWith($"{McpSecretStateCodec.Prefix}.");
        Codec.Open(state, Caller, Digest, DateTimeOffset.UtcNow).Slots.ShouldBe([new McpSecretStateSlot("s1", "/operations/0/body/a")]);
    }

    [Fact]
    public void AnotherCaller_AnotherCall_AnExpiredState_AnotherKey_OrAConfirmationState_IsInvalid()
    {
        var state = Codec.Seal(Payload());
        var other = new McpSecretStateCodec(McpTestHost.JwtKeySetting("another-key"));
        var confirmation = McpTestHost.StatesFor("secret-state-tests").Seal(new McpRequestStatePayload { PlanId = "p", UserId = 7, ApiKeyId = 12, TokenHash = "x", ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() });

        Should.Throw<McpRequestStateInvalidException>(() => Codec.Open(state, new McpRequestStateCaller(7, null), Digest, DateTimeOffset.UtcNow));
        Should.Throw<McpRequestStateInvalidException>(() => Codec.Open(state, Caller, "other-digest", DateTimeOffset.UtcNow));
        Should.Throw<McpRequestStateInvalidException>(() => Codec.Open(state, Caller, Digest, DateTimeOffset.UtcNow.AddMinutes(10)));
        Should.Throw<McpRequestStateInvalidException>(() => other.Open(state, Caller, Digest, DateTimeOffset.UtcNow));
        Should.Throw<McpRequestStateInvalidException>(() => Codec.Open(confirmation, Caller, Digest, DateTimeOffset.UtcNow));
    }

    [Fact]
    public void TheKeyInfo_AndPrefix_ArePinned()
    {
        (McpSecretStateCodec.Prefix, McpSecretStateCodec.KeyInfo).ShouldBe(("sqs1", "squid:mcp-secret-state:v1"));
    }

    [Fact]
    public void TheDigest_DoesNotDependOnPropertyOrder()
    {
        var a = new Dictionary<string, JsonElement> { ["x"] = JsonSerializer.SerializeToElement(new { a = 1, b = 2 }), ["y"] = JsonSerializer.SerializeToElement(1) };
        var b = new Dictionary<string, JsonElement> { ["y"] = JsonSerializer.SerializeToElement(1), ["x"] = JsonSerializer.SerializeToElement(new { b = 2, a = 1 }) };

        McpSecretStateCodec.ArgumentsDigest("t", a).ShouldBe(McpSecretStateCodec.ArgumentsDigest("t", b));
        McpSecretStateCodec.ArgumentsDigest("other", a).ShouldNotBe(McpSecretStateCodec.ArgumentsDigest("t", a));
    }

    private static McpSecretStatePayload Payload() => new() { UserId = 7, ApiKeyId = 12, ArgumentsDigest = Digest, Slots = [new McpSecretStateSlot("s1", "/operations/0/body/a")], ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds() };
}
