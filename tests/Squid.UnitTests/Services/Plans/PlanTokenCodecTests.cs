using System.Linq;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

public class PlanTokenCodecTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly PlanTokenCodec _codec = Codec("unit-test-jwt-key");

    [Fact]
    public void FormatConstants_ArePinned()
    {
        // Changing either makes every token in flight unreadable after the upgrade.
        PlanTokenCodec.Prefix.ShouldBe("sqp1");
        PlanTokenCodec.KeyInfo.ShouldBe("squid:plan-token:v1");
        PlanRequestHash.KeyInfo.ShouldBe("squid:plan-request-hash:v1");
    }

    [Fact]
    public void ATokenIssuedWithTheDroppedOriginField_StillReads()
    {
        // Issued before "org" was dropped from the payload (it was never checked): such a token stays valid until it expires.
        const string withOrigin = "sqp1.eyJ2IjoxLCJqdGkiOiJqdGktMSIsInN1YiI6Nywia2V5IjoxMiwib3JnIjoxLCJzcCI6MywicmgiOiJhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhIiwic2YiOiJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiIiwicmlzayI6MiwiY25mIjpmYWxzZSwibiI6MiwiaWF0IjoxODAwMDAwMDAwLCJleHAiOjE4MDAwMDA5MDB9.OupcPEWF6TjmMscB67O_YgpZvAptJDZpmo6_NuKktNE";

        _codec.Read(withOrigin, Now).Id.ShouldBe("jti-1");
    }

    [Fact]
    public void EveryDerivedKey_HasItsOwnPurpose()
    {
        new[] { PlanTokenCodec.KeyInfo, PlanRequestHash.KeyInfo, IdempotencyRequestHash.KeyInfo }.Distinct().Count().ShouldBe(3);
        JwtDerivedKey.Derive("k", PlanTokenCodec.KeyInfo).ShouldNotBe(JwtDerivedKey.Derive("k", PlanRequestHash.KeyInfo));
    }

    [Fact]
    public void Token_IsPinned_ForAFixedKeyAndPayload()
    {
        var token = _codec.Issue(Payload());

        token.ShouldBe("sqp1.eyJ2IjoxLCJqdGkiOiJqdGktMSIsInN1YiI6Nywia2V5IjoxMiwic3AiOjMsInJoIjoiYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYWFhYSIsInNmIjoiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYmJiYiIsInJpc2siOjIsImNuZiI6ZmFsc2UsIm4iOjIsImlhdCI6MTgwMDAwMDAwMCwiZXhwIjoxODAwMDAwOTAwfQ.upwxp1sDOw4d5cEgw-tHRKEqrOV67MgtSfSx9gK0lbw", customMessage: "re-pin only for a deliberate format change (new prefix and key info)");
    }

    [Fact]
    public void IssuedToken_ReadsBack_AsTheSamePayload()
    {
        var read = _codec.Read(_codec.Issue(Payload()), Now);

        read.ShouldBeEquivalentTo(Payload());
    }

    [Fact]
    public void Payload_IsReadable_AndHoldsNoRequestValue()
    {
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(_codec.Issue(Payload()).Split('.')[1]));

        json.ShouldStartWith("{\"v\":1,\"jti\":\"jti-1\",\"sub\":7,\"key\":12,\"sp\":3,\"rh\":");
    }

    [Theory]
    [InlineData("payload")]
    [InlineData("signature")]
    [InlineData("prefix")]
    [InlineData("parts")]
    [InlineData("garbage")]
    public void TamperedToken_IsInvalid(string part)
    {
        var segments = _codec.Issue(Payload()).Split('.');
        var tampered = part switch
        {
            "payload" => $"{segments[0]}.{WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(segments[1])).Replace("\"sub\":7", "\"sub\":8")))}.{segments[2]}",
            "signature" => $"{segments[0]}.{segments[1]}.{WebEncoders.Base64UrlEncode(new byte[32])}",
            "prefix" => $"sqp2.{segments[1]}.{segments[2]}",
            "parts" => $"{segments[0]}.{segments[1]}",
            _ => "not a token"
        };

        Should.Throw<PlanTokenInvalidException>(() => _codec.Read(tampered, Now));
    }

    [Fact]
    public void TokenSignedWithAnotherJwtKey_IsInvalid()
    {
        Should.Throw<PlanTokenInvalidException>(() => _codec.Read(Codec("another-jwt-key").Issue(Payload()), Now));
    }

    [Fact]
    public void TokenOfAnotherVersion_IsInvalid_EvenWhenSignedHere()
    {
        var token = _codec.Issue(new PlanTokenPayload { Version = 2, Id = "jti-1", UserId = 7, ExpiresAt = Now.AddMinutes(5).ToUnixTimeSeconds() });

        Should.Throw<PlanTokenInvalidException>(() => _codec.Read(token, Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ExpiredToken_IsRefusedAsExpired(int secondsPastExpiry)
    {
        var token = _codec.Issue(Payload());

        var expired = Should.Throw<PlanExpiredException>(() => _codec.Read(token, DateTimeOffset.FromUnixTimeSeconds(Payload().ExpiresAt + secondsPastExpiry)));

        expired.ExpiredAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(Payload().ExpiresAt));
    }

    [Theory]
    [InlineData(7, 12, 3, true)]
    [InlineData(8, 12, 3, false)]     // another user
    [InlineData(7, 13, 3, false)]     // another API key of the same user
    [InlineData(7, null, 3, false)]   // the same user's session
    [InlineData(7, 12, 4, false)]     // another space
    public void Token_IsAcceptedOnlyFromWhomItWasIssuedTo(int userId, int? apiKeyId, int spaceId, bool accepted)
    {
        var payload = _codec.Read(_codec.Issue(Payload()), Now);

        if (accepted) Should.NotThrow(() => PlanTokenCodec.EnsureIssuedTo(payload, userId, apiKeyId, spaceId));
        else Should.Throw<PlanTokenInvalidException>(() => PlanTokenCodec.EnsureIssuedTo(payload, userId, apiKeyId, spaceId));
    }

    private static PlanTokenPayload Payload() => new()
    {
        Id = "jti-1",
        UserId = 7,
        ApiKeyId = 12,
        SpaceId = 3,
        RequestHash = new string('a', 64),
        StateFingerprint = new string('b', 64),
        Risk = ChangeRisk.Medium,
        RequiresConfirmation = false,
        Operations = 2,
        IssuedAt = Now.ToUnixTimeSeconds(),
        ExpiresAt = Now.AddMinutes(15).ToUnixTimeSeconds()
    };

    private static PlanTokenCodec Codec(string jwtKey) => new(new JwtSymmetricKeySetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = jwtKey }).Build()));
}
