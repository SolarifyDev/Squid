using Microsoft.AspNetCore.Http;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Core.Settings.Server;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Enums.Events;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Uploads;

public class PackageUploadTicketIssuerTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private static readonly string Sha = new('A', 64);

    private readonly PushHarness _harness = new();
    private readonly PackageUploadTicketCodec _codec = PackageUploadTicketCodecTests.Codec("unit-test-jwt-key");
    private readonly RecordedTickets _records = new();

    [Fact]
    public async Task TheTicket_BindsTheCaller_TheSpace_AndTheFile_AndLivesTenMinutes()
    {
        var issued = await Issuer().IssueAsync(Command(), CancellationToken.None);
        var ticket = _codec.ReadSigned(TicketOf(issued.UploadUrl));

        ticket.UserId.ShouldBe(7);
        ticket.ApiKeyId.ShouldBe(12);
        ticket.Origin.ShouldBe(CallerOrigin.Mcp);
        ticket.SpaceId.ShouldBe(PushHarness.SpaceId);
        ticket.PackageId.ShouldBe("Acme.Web");
        ticket.PackageVersion.ShouldBe("1.2.3");
        ticket.SizeBytes.ShouldBe(42);
        ticket.Sha256.ShouldBe(new string('a', 64), "stored lower-case, as the upload hashes it");
        ticket.Id.Length.ShouldBe(32);
        issued.ExpiresAt.ShouldBe(Now.AddMinutes(10));
    }

    [Fact]
    public async Task EveryTicket_HasItsOwnId()
    {
        var first = _codec.ReadSigned(TicketOf((await Issuer().IssueAsync(Command(), CancellationToken.None)).UploadUrl));
        var second = _codec.ReadSigned(TicketOf((await Issuer().IssueAsync(Command(), CancellationToken.None)).UploadUrl));

        first.Id.ShouldNotBe(second.Id);
    }

    [Fact]
    public async Task TheUrl_IsOnTheRequestsOrigin_AndTheCurlSendsTheRawFile()
    {
        var issued = await Issuer().IssueAsync(Command(), CancellationToken.None);

        issued.UploadUrl.ShouldStartWith("https://squid.example.test:8443/base/api/v2/package-uploads/squ1.");
        issued.Method.ShouldBe("POST");
        issued.Headers.ShouldBeEmpty();
        issued.Curl.ShouldBe($"curl -sS --fail-with-body -T '<file>' -X POST -H 'Content-Type: application/octet-stream' '{issued.UploadUrl}'");
    }

    [Fact]
    public async Task TheConfiguredExternalUrl_WinsOverTheRequestsOrigin()
    {
        var issued = await Issuer(externalUrl: "https://squid.example.com/").IssueAsync(Command(), CancellationToken.None);

        issued.UploadUrl.ShouldStartWith("https://squid.example.com/api/v2/package-uploads/squ1.");
    }

    [Fact]
    public async Task ASessionsTicket_HasNoKey()
    {
        var issued = await Issuer(apiKeyId: null).IssueAsync(Command(), CancellationToken.None);

        _codec.ReadSigned(TicketOf(issued.UploadUrl)).ApiKeyId.ShouldBeNull();
    }

    [Fact]
    public async Task NoVersion_LeavesItToTheVersionRule()
    {
        var command = Command();
        command.Version = "  ";

        var issued = await Issuer().IssueAsync(command, CancellationToken.None);

        _codec.ReadSigned(TicketOf(issued.UploadUrl)).PackageVersion.ShouldBeNull();
    }

    [Fact]
    public async Task AFileOverTheFeedsLimit_GetsNoTicket()
    {
        var command = Command();
        command.SizeBytes = BuiltInFeed.MaxPackageSizeBytes + 1;

        await Should.ThrowAsync<PackageTooLargeException>(() => Issuer().IssueAsync(command, CancellationToken.None));
    }

    [Fact]
    public async Task AnInvalidPackageId_GetsNoTicket()
    {
        var command = Command();
        command.PackageId = "../etc";

        await Should.ThrowAsync<InvalidPackageIdException>(() => Issuer().IssueAsync(command, CancellationToken.None));
    }

    [Fact]
    public async Task ASpaceWithoutItsBuiltInFeed_GetsNoTicket()
    {
        var command = Command();
        command.SpaceId = PushHarness.SpaceId + 1;

        await Should.ThrowAsync<BuiltInFeedNotFoundException>(() => Issuer().IssueAsync(command, CancellationToken.None));
    }

    [Theory]
    [InlineData("https", "squid.example.test", "", false)]       // TLS seen by Squid
    [InlineData("http", "squid.example.test", "", true)]         // plain HTTP from beyond loopback: likely a TLS proxy
    [InlineData("http", "localhost", "", false)]
    [InlineData("http", "127.0.0.1", "", false)]
    [InlineData("http", "[::1]", "", false)]
    [InlineData("http", "squid.example.test", "https://squid.example.com", false)]   // the operator said where clients reach Squid
    public async Task APlainHttpOrigin_WithoutAnExternalUrl_IsAWarning_ForTheOperator(string scheme, string host, string externalUrl, bool warned)
    {
        var issued = await Issuer(externalUrl: externalUrl, scheme: scheme, host: host).IssueAsync(Command(), CancellationToken.None);

        if (warned) issued.Warning.ShouldBe(PackageUploadUrls.PlainHttpWarning);
        else issued.Warning.ShouldBeNull();
    }

    // The page a person opens takes the request's origin only from this machine: elsewhere the Host header is the client's word.
    [Theory]
    [InlineData("", "127.0.0.1", "https://squid.example.test:8443/base/uploads/", false)]
    [InlineData("", "::1", "https://squid.example.test:8443/base/uploads/", false)]
    [InlineData("", "203.0.113.7", "/uploads/", true)]
    [InlineData("https://squid.example.com/", "203.0.113.7", "https://squid.example.com/uploads/", false)]
    public async Task ThePageUrl_IsAbsolute_UnderTheExternalUrl_OrForARequestFromThisMachine_ElseOnlyThePath(string externalUrl, string remoteIp, string expectedPrefix, bool warned)
    {
        var issued = await Issuer(externalUrl: externalUrl, remoteIp: remoteIp).IssueAsync(Command(), CancellationToken.None);

        issued.PageUrl.ShouldStartWith($"{expectedPrefix}squ1.");
        TicketOf(issued.PageUrl).ShouldBe(TicketOf(issued.UploadUrl), "the page uploads with the same ticket");

        if (warned) issued.Warning.ShouldBe(PackageUploadUrls.PagePathOnlyWarning);
        else issued.Warning.ShouldBeNull();
    }

    [Fact]
    public async Task APlainHttpRequestFromAnotherMachine_WithoutAnExternalUrl_GetsBothWarnings()
    {
        var issued = await Issuer(scheme: "http", remoteIp: "203.0.113.7").IssueAsync(Command(), CancellationToken.None);

        issued.Warning.ShouldBe($"{PackageUploadUrls.PlainHttpWarning} {PackageUploadUrls.PagePathOnlyWarning}");
    }

    // ── The ticket's record and public id ───────────────────────────────────

    [Fact]
    public async Task EveryIssuedTicket_IsRecordedAsPending_UnderItsPublicId()
    {
        var issued = await Issuer().IssueAsync(Command(), CancellationToken.None);
        var ticket = _codec.ReadSigned(TicketOf(issued.UploadUrl));

        issued.TicketId.ShouldBe(ticket.Id);
        issued.UploadUrl.ShouldNotContain(issued.TicketId, Case.Insensitive, "the public id is not the credential: the ticket carries it base64url-encoded inside its signed payload only");
        _records.Issued.ShouldHaveSingleItem().Id.ShouldBe(ticket.Id);
    }

    [Fact]
    public async Task AFileOverTheLimit_IsNotRecorded()
    {
        var command = Command();
        command.SizeBytes = BuiltInFeed.MaxPackageSizeBytes + 1;

        await Should.ThrowAsync<PackageTooLargeException>(() => Issuer().IssueAsync(command, CancellationToken.None));

        _records.Issued.ShouldBeEmpty();
    }

    // ── Page mode ───────────────────────────────────────────────────────────

    [Fact]
    public async Task APageTicket_WithoutAFile_BindsTheModeAndTheFeedsLimit_AndHasNoCurl()
    {
        var command = Command();
        (command.Mode, command.SizeBytes, command.Sha256) = (PackageUploadMode.Page, null, null);

        var issued = await Issuer().IssueAsync(command, CancellationToken.None);
        var ticket = _codec.ReadSigned(TicketOf(issued.UploadUrl));

        (ticket.Mode, ticket.SizeBytes, ticket.Sha256, ticket.MaxSizeBytes, ticket.BindsFile).ShouldBe((PackageUploadMode.Page, 0L, (string)null, BuiltInFeed.MaxPackageSizeBytes, false));
        (ticket.UserId, ticket.SpaceId, ticket.PackageId, ticket.PackageVersion).ShouldBe((7, PushHarness.SpaceId, "Acme.Web", "1.2.3"));
        issued.Mode.ShouldBe(PackageUploadMode.Page);
        issued.Curl.ShouldBeNull("the page declares the file; a curl without its declaration would be refused");
        issued.PageUrl.ShouldContain(TicketOf(issued.UploadUrl));
        issued.ExpiresAt.ShouldBe(Now.Add(PackageUploadTicketCodec.Lifetime));
    }

    [Fact]
    public async Task APageTicket_WithAFile_BindsItAsCurlDoes()
    {
        var command = Command();
        command.Mode = PackageUploadMode.Page;

        var ticket = _codec.ReadSigned(TicketOf((await Issuer().IssueAsync(command, CancellationToken.None)).UploadUrl));

        (ticket.Mode, ticket.SizeBytes, ticket.Sha256, ticket.MaxSizeBytes).ShouldBe((PackageUploadMode.Page, 42L, new string('a', 64), 0L));
    }

    // Pin: a curl ticket is written exactly as before page mode existed (no mode, no limit in its payload).
    [Fact]
    public async Task ACurlTicketsPayload_HasNoModeOrLimit()
    {
        var issued = await Issuer().IssueAsync(Command(), CancellationToken.None);
        var payload = System.Text.Encoding.UTF8.GetString(Base64Url(TicketOf(issued.UploadUrl).Split('.')[1]));

        payload.ShouldNotContain("\"mode\"");
        payload.ShouldNotContain("\"max\"");
        issued.Curl.ShouldNotBeNull();
        issued.Mode.ShouldBe(PackageUploadMode.Curl);
    }

    private static byte[] Base64Url(string segment) => Convert.FromBase64String(segment.Replace('-', '+').Replace('_', '/').PadRight(segment.Length + (4 - segment.Length % 4) % 4, '='));

    private PackageUploadTicketIssuer Issuer(int? apiKeyId = 12, string externalUrl = "", string scheme = "https", string host = "squid.example.test", string remoteIp = "127.0.0.1")
    {
        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.Id).Returns(7);

        var provenance = new Mock<IRequestProvenanceAccessor>();
        provenance.SetupGet(p => p.Current).Returns(new RequestProvenance(apiKeyId == null ? EventIdentityEstablishedWith.SessionCookie : EventIdentityEstablishedWith.ApiKey, apiKeyId, null) { Origin = CallerOrigin.Mcp });

        var urls = new PackageUploadUrls(new HttpContextAccessor { HttpContext = Request(scheme, host, remoteIp) }, new ServerUrlSetting { ExternalUrl = externalUrl });
        var catalog = new BuiltInPackageCatalog(new FakeFeedLocator(_harness.Feed), _harness.Packages);

        return new PackageUploadTicketIssuer(_codec, catalog, _records, urls, user.Object, provenance.Object, new FixedTime(Now));
    }

    private static DefaultHttpContext Request(string scheme, string host, string remoteIp)
    {
        var context = new DefaultHttpContext();

        context.Connection.RemoteIpAddress = System.Net.IPAddress.Parse(remoteIp);

        context.Request.Scheme = scheme;
        context.Request.Host = new HostString(host, 8443);
        context.Request.PathBase = "/base";

        return context;
    }

    private static CreatePackageUploadTicketCommand Command() => new() { SpaceId = PushHarness.SpaceId, PackageId = "Acme.Web", Version = "1.2.3", SizeBytes = 42, Sha256 = Sha };

    private static string TicketOf(string url) => url[(url.LastIndexOf('/') + 1)..];

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class RecordedTickets : IPackageUploadTicketRecords
    {
        public List<PackageUploadTicketPayload> Issued { get; } = new();

        public Task RecordIssuedAsync(PackageUploadTicketPayload ticket, CancellationToken ct)
        {
            Issued.Add(ticket);

            return Task.CompletedTask;
        }

        public Task<PackageUploadTicketStatusDto> GetAsync(string ticketId, int userId, CancellationToken ct) => Task.FromResult<PackageUploadTicketStatusDto>(null);
    }
}
