using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Uploads;

public class PackageUploadTicketCodecTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly PackageUploadTicketCodec _codec = Codec("unit-test-jwt-key");

    [Fact]
    public void FormatConstants_AndLifetime_ArePinned()
    {
        // Changing the prefix or key info makes every ticket in flight unreadable after the upgrade; the lifetime is the spec's ten minutes.
        PackageUploadTicketCodec.Prefix.ShouldBe("squ1");
        PackageUploadTicketCodec.KeyInfo.ShouldBe("squid:package-upload-ticket:v1");
        PackageUploadTicketCodec.Lifetime.ShouldBe(TimeSpan.FromMinutes(10));
    }

    [Fact]
    public void Ticket_IsPinned_ForAFixedKeyAndPayload()
    {
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(_codec.Issue(Payload()).Split('.')[1]));

        json.ShouldBe($"{{\"v\":1,\"jti\":\"t-1\",\"sub\":7,\"key\":12,\"org\":2,\"sp\":3,\"pkg\":\"Acme.Web\",\"ver\":\"1.2.3\",\"size\":42,\"sha\":\"{Sha}\",\"exp\":1800000600}}", "re-pin only for a deliberate format change (new prefix and key info)");
    }

    // Written last and only for an app, so every other ticket stays byte for byte what an earlier server writes and reads.
    [Fact]
    public void AnAppsTicket_CarriesTheApp_AfterEverythingElse()
    {
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(_codec.Issue(Payload(projectId: 12)).Split('.')[1]));

        json.ShouldEndWith("\"exp\":1800000600,\"prj\":12}");
        _codec.Read(_codec.Issue(Payload(projectId: 12)), Now).ShouldBeEquivalentTo(Payload(projectId: 12));
    }

    [Fact]
    public void IssuedTicket_ReadsBack_AsTheSamePayload()
    {
        _codec.Read(_codec.Issue(Payload()), Now).ShouldBeEquivalentTo(Payload());
    }

    [Theory]
    [InlineData("package")]
    [InlineData("app")]
    [InlineData("space")]
    [InlineData("size")]
    [InlineData("digest")]
    [InlineData("user")]
    [InlineData("key")]
    [InlineData("expiry")]
    [InlineData("signature")]
    [InlineData("prefix")]
    [InlineData("parts")]
    [InlineData("garbage")]
    public void TamperedTicket_IsInvalid(string part)
    {
        var segments = _codec.Issue(Payload()).Split('.');
        var tampered = part switch
        {
            "app" => Rewrite(_codec.Issue(Payload(projectId: 12)).Split('.'), "\"prj\":12", "\"prj\":13"),
            "package" => Rewrite(segments, "\"pkg\":\"Acme.Web\"", "\"pkg\":\"Acme.Api\""),
            "space" => Rewrite(segments, "\"sp\":3", "\"sp\":4"),
            "size" => Rewrite(segments, "\"size\":42", "\"size\":43"),
            "digest" => Rewrite(segments, Sha, new string('b', 64)),
            "user" => Rewrite(segments, "\"sub\":7", "\"sub\":8"),
            "key" => Rewrite(segments, "\"key\":12", "\"key\":13"),
            "expiry" => Rewrite(segments, "\"exp\":1800000600", "\"exp\":1900000600"),
            "signature" => $"{segments[0]}.{segments[1]}.{WebEncoders.Base64UrlEncode(new byte[32])}",
            "prefix" => $"squ2.{segments[1]}.{segments[2]}",
            "parts" => $"{segments[0]}.{segments[1]}",
            _ => "not a ticket"
        };

        Should.Throw<PackageUploadTicketInvalidException>(() => _codec.Read(tampered, Now));
    }

    [Fact]
    public void TicketSignedWithAnotherJwtKey_IsInvalid()
    {
        Should.Throw<PackageUploadTicketInvalidException>(() => _codec.Read(Codec("another-jwt-key").Issue(Payload()), Now));
    }

    // Each purpose has its own key: a plan token is no ticket and a ticket is no plan token, even signed by the same server.
    [Fact]
    public void APlanToken_IsNoTicket_AndATicket_IsNoPlanToken()
    {
        var planCodec = new PlanTokenCodec(Setting("unit-test-jwt-key"));
        var planToken = planCodec.Issue(new Squid.Message.Models.Plans.PlanTokenPayload { Id = "t-1", UserId = 7, ExpiresAt = Now.AddMinutes(5).ToUnixTimeSeconds() });
        var ticket = _codec.Issue(Payload());

        Should.Throw<PackageUploadTicketInvalidException>(() => _codec.Read($"{PackageUploadTicketCodec.Prefix}.{planToken.Split('.')[1]}.{planToken.Split('.')[2]}", Now));
        Should.Throw<PlanTokenInvalidException>(() => planCodec.Read($"{PlanTokenCodec.Prefix}.{ticket.Split('.')[1]}.{ticket.Split('.')[2]}", Now));
    }

    [Fact]
    public void TicketOfAnotherVersion_OrWithoutAnId_IsInvalid_EvenWhenSignedHere()
    {
        Should.Throw<PackageUploadTicketInvalidException>(() => _codec.Read(_codec.Issue(new PackageUploadTicketPayload { Version = 2, Id = "t-1", ExpiresAt = Now.AddMinutes(5).ToUnixTimeSeconds() }), Now));
        Should.Throw<PackageUploadTicketInvalidException>(() => _codec.Read(_codec.Issue(new PackageUploadTicketPayload { Id = null, ExpiresAt = Now.AddMinutes(5).ToUnixTimeSeconds() }), Now));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void ExpiredTicket_IsRefusedAsExpired_ButStillReadsSigned(int secondsPastExpiry)
    {
        var ticket = _codec.Issue(Payload());

        var expired = Should.Throw<PackageUploadTicketExpiredException>(() => _codec.Read(ticket, DateTimeOffset.FromUnixTimeSeconds(Payload().ExpiresAt + secondsPastExpiry)));

        expired.ExpiredAt.ShouldBe(DateTimeOffset.FromUnixTimeSeconds(Payload().ExpiresAt));
        _codec.ReadSigned(ticket).Id.ShouldBe("t-1");
    }

    [Fact]
    public void ATicket_OneSecondBeforeItsExpiry_Reads() => _codec.Read(_codec.Issue(Payload()), DateTimeOffset.FromUnixTimeSeconds(Payload().ExpiresAt - 1)).Id.ShouldBe("t-1");

    [Theory]
    [InlineData(7, 3, 0, 0, true)]
    [InlineData(8, 3, 0, 0, false)]     // another user
    [InlineData(null, 3, 0, 0, false)]  // no one
    [InlineData(7, 4, 0, 0, false)]     // another space
    [InlineData(7, 3, 12, 12, true)]
    [InlineData(7, 3, 12, 13, false)]   // another app
    [InlineData(7, 3, 12, 0, false)]    // an app's ticket as one of the space's packages
    [InlineData(7, 3, 0, 12, false)]    // and the other way round
    public void Ticket_IsAcceptedOnlyFromWhomAndForWhatItWasIssued(int? userId, int spaceId, int issuedForProject, int projectId, bool accepted)
    {
        var payload = _codec.Read(_codec.Issue(Payload(issuedForProject)), Now);

        if (accepted) Should.NotThrow(() => PackageUploadTicketCodec.EnsureIssuedTo(payload, userId, spaceId, projectId));
        else Should.Throw<PackageUploadTicketInvalidException>(() => PackageUploadTicketCodec.EnsureIssuedTo(payload, userId, spaceId, projectId));
    }

    public static readonly string Sha = new('a', 64);

    public static PackageUploadTicketPayload Payload(int projectId = 0) => new()
    {
        Id = "t-1",
        UserId = 7,
        ApiKeyId = 12,
        Origin = CallerOrigin.Mcp,
        SpaceId = 3,
        PackageId = "Acme.Web",
        PackageVersion = "1.2.3",
        SizeBytes = 42,
        Sha256 = Sha,
        ExpiresAt = Now.AddMinutes(10).ToUnixTimeSeconds(),
        ProjectId = projectId
    };

    public static PackageUploadTicketCodec Codec(string jwtKey) => new(Setting(jwtKey));

    private static JwtSymmetricKeySetting Setting(string jwtKey) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = jwtKey }).Build());

    private static string Rewrite(string[] segments, string from, string to)
    {
        var json = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(segments[1]));

        json.ShouldContain(from);

        return $"{segments[0]}.{WebEncoders.Base64UrlEncode(Encoding.UTF8.GetBytes(json.Replace(from, to)))}.{segments[2]}";
    }
}
