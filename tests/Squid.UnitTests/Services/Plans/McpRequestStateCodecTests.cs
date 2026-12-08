using System.Linq;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>
/// The request state of an MCP confirmation and the default idempotency key of an MCP apply: the state opens only as sealed, for the caller and
/// token it was sealed for, before it expires, under the same JWT key (its own purpose); anything else is RequestStateInvalid, never saying why.
/// </summary>
public class McpRequestStateCodecTests
{
    private const string Token = "sqp1.the-plan-token";

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static readonly McpRequestStateCaller Caller = new(7, 12);

    private readonly McpRequestStateCodec _codec = Codec("unit-test-jwt-key");

    [Fact]
    public void FormatConstants_ArePinned_AndTheKeyHasItsOwnPurpose()
    {
        McpRequestStateCodec.Prefix.ShouldBe("sqm1");
        McpRequestStateCodec.KeyInfo.ShouldBe("squid:mcp-request-state:v1");
        new[] { McpRequestStateCodec.KeyInfo, PlanTokenCodec.KeyInfo, PlanRequestHash.KeyInfo, IdempotencyRequestHash.KeyInfo }.Distinct().Count().ShouldBe(4);
        McpRequestStateInvalidException.ErrorKind.ShouldBe("RequestStateInvalid");
    }

    [Fact]
    public void ASealedState_OpensAsTheSamePayload()
    {
        _codec.Open(_codec.Seal(Payload()), Caller, Token, Now).ShouldBeEquivalentTo(Payload());
    }

    [Fact]
    public void ThePayload_HoldsIdsHashesAndTimesOnly()
    {
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(_codec.Seal(Payload()).Split('.')[1]));

        json.ShouldBe($"{{\"v\":1,\"plan\":\"plan-1\",\"sub\":7,\"key\":12,\"th\":\"{McpRequestStateCodec.TokenHash(Token)}\",\"exp\":{Now.AddMinutes(5).ToUnixTimeSeconds()}}}");
        json.ShouldNotContain(Token);
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("signature")]
    [InlineData("prefix")]
    [InlineData("parts")]
    [InlineData("null")]
    public void ATamperedState_IsInvalid(string part)
    {
        var segments = _codec.Seal(Payload()).Split('.');
        var tampered = part switch
        {
            "payload" => $"{segments[0]}.{WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(segments[1])).Replace("\"sub\":7", "\"sub\":8")))}.{segments[2]}",
            "signature" => $"{segments[0]}.{segments[1]}.{segments[2][..^2]}AA",
            "prefix" => $"sqp1.{segments[1]}.{segments[2]}",
            "parts" => $"{segments[0]}.{segments[1]}",
            _ => null
        };

        Should.Throw<McpRequestStateInvalidException>(() => _codec.Open(tampered, Caller, Token, Now));
    }

    [Theory]
    [InlineData(8, 12, Token, "another user")]
    [InlineData(7, 13, Token, "another API key")]
    [InlineData(7, null, Token, "a session instead of the key")]
    [InlineData(7, 12, "sqp1.another-token", "another plan token")]
    public void AStateBroughtBackByAnotherCallerOrForAnotherToken_IsInvalid(int userId, int? apiKeyId, string token, string what)
    {
        Should.Throw<McpRequestStateInvalidException>(() => _codec.Open(_codec.Seal(Payload()), new McpRequestStateCaller(userId, apiKeyId), token, Now), what);
    }

    [Fact]
    public void AnExpiredState_IsInvalid()
    {
        var state = _codec.Seal(Payload());

        Should.Throw<McpRequestStateInvalidException>(() => _codec.Open(state, Caller, Token, Now.AddMinutes(5)));
        Should.NotThrow(() => _codec.Open(state, Caller, Token, Now.AddMinutes(5).AddSeconds(-1)));
    }

    // Both are derived from the JWT key: rotating it invalidates every state in flight, as it does every plan token.
    [Fact]
    public void RotatingTheJwtKey_InvalidatesTheStateAndThePlanToken()
    {
        var state = _codec.Seal(Payload());
        var token = PlanCodec("unit-test-jwt-key").Issue(new PlanTokenPayload { Id = "jti-1", UserId = 7, ExpiresAt = Now.AddMinutes(5).ToUnixTimeSeconds(), Risk = ChangeRisk.Low });

        Should.Throw<McpRequestStateInvalidException>(() => Codec("rotated-jwt-key").Open(state, Caller, Token, Now));
        Should.Throw<PlanTokenInvalidException>(() => PlanCodec("rotated-jwt-key").Read(token, Now));
    }

    [Fact]
    public void APlanToken_IsNoState_NorTheReverse()
    {
        var token = PlanCodec("unit-test-jwt-key").Issue(new PlanTokenPayload { Id = "jti-1", UserId = 7, ExpiresAt = Now.AddMinutes(5).ToUnixTimeSeconds() });

        Should.Throw<McpRequestStateInvalidException>(() => _codec.Open(token, Caller, Token, Now));
        Should.Throw<PlanTokenInvalidException>(() => PlanCodec("unit-test-jwt-key").Read(_codec.Seal(Payload()), Now));
    }

    // ── Default idempotency key ─────────────────────────────────────────────

    [Fact]
    public void TheDefaultKey_IsMcpAndThe32FirstHexCharsOfTheTokensSha256()
    {
        McpIdempotencyKeys.DefaultFor("abc").ShouldBe("mcp-ba7816bf8f01cfea414140de5dae2223");
        IdempotencyHeaders.IsValidKey(McpIdempotencyKeys.DefaultFor(Token)).ShouldBeTrue();
        McpIdempotencyKeys.DefaultFor(Token).ShouldBe(McpIdempotencyKeys.DefaultFor(Token));
        McpIdempotencyKeys.DefaultFor(Token).ShouldNotBe(McpIdempotencyKeys.DefaultFor("sqp1.another-token"));
    }

    private static McpRequestStatePayload Payload() => new() { PlanId = "plan-1", UserId = 7, ApiKeyId = 12, TokenHash = McpRequestStateCodec.TokenHash(Token), ExpiresAt = Now.AddMinutes(5).ToUnixTimeSeconds() };

    private static McpRequestStateCodec Codec(string jwtKey) => new(Setting(jwtKey));

    private static PlanTokenCodec PlanCodec(string jwtKey) => new(Setting(jwtKey));

    private static JwtSymmetricKeySetting Setting(string jwtKey) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = jwtKey }).Build());
}
