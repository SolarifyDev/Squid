using System.Linq;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Machines.Enrollment;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Core.Settings.Authentication;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Machines;

namespace Squid.UnitTests.Services.Machines.Enrollment;

public class TargetEnrollmentTicketCodecTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly TargetEnrollmentTicketCodec _codec = Codec("unit-test-jwt-key");

    [Fact]
    public void FormatConstants_ArePinned()
    {
        // Changing the prefix or key info makes every ticket in flight, and every one a Kubernetes agent keeps for its restarts, unreadable.
        TargetEnrollmentTicketCodec.Prefix.ShouldBe("sqe1");
        TargetEnrollmentTicketCodec.KeyInfo.ShouldBe("squid:target-enrollment-ticket:v1");
    }

    [Fact]
    public void Ticket_IsPinned_ForAFixedKeyAndPayload()
    {
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(_codec.Issue(Payload()).Split('.')[1]));

        json.ShouldBe("{\"v\":1,\"jti\":\"t-1\",\"sub\":7,\"key\":12,\"org\":2,\"sp\":3,\"kind\":2,\"env\":[4,5],\"roles\":[\"web\"],\"name\":\"k8s-1\",\"subid\":\"sub-1\",\"lhost\":null,\"exp\":1800001800}", "re-pin only for a deliberate format change (new prefix and key info)");
    }

    [Fact]
    public void IssuedTicket_ReadsBack_AsTheSamePayload_EvenExpired()
    {
        var ticket = _codec.Issue(Payload());

        _codec.ReadSigned(ticket).ShouldBeEquivalentTo(Payload());
        TargetEnrollmentTicketCodec.IsExpired(Payload(), Now).ShouldBeFalse();
        TargetEnrollmentTicketCodec.IsExpired(Payload(), DateTimeOffset.FromUnixTimeSeconds(Payload().ExpiresAt)).ShouldBeTrue();
    }

    // Base64url and dots only: the installers pass it unquoted-safe in a shell argument and a helm --set value.
    [Fact]
    public void Ticket_HoldsOnlyCharactersAShellAndHelmPassAsTheyAre() => _codec.Issue(Payload()).ShouldMatch("^sqe1\\.[A-Za-z0-9_\\-]+\\.[A-Za-z0-9_\\-]+$");

    [Theory]
    [InlineData("environments")]
    [InlineData("roles")]
    [InlineData("kind")]
    [InlineData("space")]
    [InlineData("subscription")]
    [InlineData("expiry")]
    [InlineData("signature")]
    [InlineData("prefix")]
    [InlineData("garbage")]
    public void TamperedTicket_IsInvalid(string part)
    {
        var segments = _codec.Issue(Payload()).Split('.');
        var tampered = part switch
        {
            "environments" => Rewrite(segments, "\"env\":[4,5]", "\"env\":[4,5,6]"),
            "roles" => Rewrite(segments, "\"roles\":[\"web\"]", "\"roles\":[\"web\",\"admin\"]"),
            "kind" => Rewrite(segments, "\"kind\":2", "\"kind\":6"),
            "space" => Rewrite(segments, "\"sp\":3", "\"sp\":4"),
            "subscription" => Rewrite(segments, "\"subid\":\"sub-1\"", "\"subid\":\"sub-2\""),
            "expiry" => Rewrite(segments, "\"exp\":1800001800", "\"exp\":1900001800"),
            "signature" => $"{segments[0]}.{segments[1]}.{WebEncoders.Base64UrlEncode(new byte[32])}",
            "prefix" => $"sqe2.{segments[1]}.{segments[2]}",
            _ => "not a ticket"
        };

        Should.Throw<TargetEnrollmentTicketInvalidException>(() => _codec.ReadSigned(tampered));
    }

    [Fact]
    public void TicketSignedWithAnotherJwtKey_IsInvalid() => Should.Throw<TargetEnrollmentTicketInvalidException>(() => _codec.ReadSigned(Codec("another-jwt-key").Issue(Payload())));

    // Each ticket has its own key: an upload ticket is no enrollment ticket, nor the reverse, even signed by the same server.
    [Fact]
    public void AnUploadTicket_IsNoEnrollmentTicket_AndTheReverse()
    {
        var uploads = Squid.UnitTests.Services.Packages.BuiltIn.Uploads.PackageUploadTicketCodecTests.Codec("unit-test-jwt-key");
        var upload = uploads.Issue(Squid.UnitTests.Services.Packages.BuiltIn.Uploads.PackageUploadTicketCodecTests.Payload()).Split('.');
        var enrollment = _codec.Issue(Payload()).Split('.');

        Should.Throw<TargetEnrollmentTicketInvalidException>(() => _codec.ReadSigned($"{TargetEnrollmentTicketCodec.Prefix}.{upload[1]}.{upload[2]}"));
        Should.Throw<PackageUploadTicketInvalidException>(() => uploads.ReadSigned($"{PackageUploadTicketCodec.Prefix}.{enrollment[1]}.{enrollment[2]}"));
    }

    [Theory]
    [InlineData("sqe1.a.b", true)]
    [InlineData("sqe1.", true)]
    [InlineData("sqe1", false)]
    [InlineData("API" + "-ABCDEFGHIJKLMNOPQRSTUVWXYZ012345", false)]
    [InlineData("squ1.a.b", false)]
    [InlineData(null, false)]
    public void LooksLikeTicket_TellsATicketApartFromAnApiKey(string credential, bool expected) => TargetEnrollmentTicketCodec.LooksLikeTicket(credential).ShouldBe(expected);

    public static TargetEnrollmentTicketPayload Payload() => new()
    {
        Id = "t-1",
        UserId = 7,
        ApiKeyId = 12,
        Origin = CallerOrigin.Mcp,
        SpaceId = 3,
        Kind = CommunicationStyle.KubernetesAgent,
        EnvironmentIds = [4, 5],
        Roles = ["web"],
        MachineName = "k8s-1",
        SubscriptionId = "sub-1",
        ExpiresAt = Now.AddMinutes(30).ToUnixTimeSeconds()
    };

    public static TargetEnrollmentTicketCodec Codec(string jwtKey) => new(new JwtSymmetricKeySetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = jwtKey }).Build()));

    private static string Rewrite(string[] segments, string from, string to)
    {
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(segments[1]));

        json.ShouldContain(from);

        return $"{segments[0]}.{WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(json.Replace(from, to)))}.{segments[2]}";
    }
}
