using System.IO;
using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Uploads;

/// <summary>
/// The ticketed upload over the real push ingestion (in memory: format detection, verification, dedup, recording): the ticket is read, bound,
/// taken once and given back on failure; the file must be the one the ticket names; the event names the caller the ticket was issued to.
/// </summary>
public class TicketedPackageUploaderTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly PushHarness _harness = new();
    private readonly PackageUploadTicketCodec _codec = PackageUploadTicketCodecTests.Codec("unit-test-jwt-key");
    private readonly InMemoryTicketUses _uses = new();
    private readonly List<Event> _events = new();
    private readonly byte[] _file = TestArchives.Zip(("index.html", "<h1>hi</h1>"));

    [Fact]
    public async Task TheNamedFile_IsStoredAsThePackageAndVersionOfTheTicket_AndTheTicketIsUsedUp()
    {
        var pushed = await Uploader().UploadAsync(Upload(Ticket(), _file), CancellationToken.None);

        pushed.Package.PackageId.ShouldBe("Acme.Web");
        pushed.Package.Version.ShouldBe("1.2.3");
        pushed.Package.Sha256.ShouldBe(TestArchives.Sha256Of(_file));
        pushed.Package.PublishedBy.ShouldBe(7);
        _uses.Finished.ShouldBe(["t-1"]);
        _uses.Released.ShouldBeEmpty();
    }

    [Fact]
    public async Task TheEvent_NamesTheCallerTheTicketWasIssuedTo_WithItsKeyAndEntry()
    {
        await Uploader().UploadAsync(Upload(Ticket(), _file), CancellationToken.None);

        var recorded = _events.ShouldHaveSingleItem();

        recorded.Category.ShouldBe(EventCategory.DocumentCreated);
        recorded.SpaceId.ShouldBe(PushHarness.SpaceId);
        recorded.UserId.ShouldBe(7);
        recorded.ApiKeyId.ShouldBe(12);
        recorded.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.ApiKey);
        recorded.Origin.ShouldBe(CallerOrigin.Mcp);
        recorded.ReferencesJson.ShouldContain("Acme.Web 1.2.3 (uploaded with a one-time ticket)");
    }

    [Fact]
    public async Task ASecondUpload_WithTheSameTicket_IsRefusedAsUsed_AndStoresNothing()
    {
        await Uploader().UploadAsync(Upload(Ticket(), _file), CancellationToken.None);

        await Should.ThrowAsync<PackageUploadTicketUsedException>(() => Uploader().UploadAsync(Upload(Ticket(), _file), CancellationToken.None));

        _harness.Packages.Rows.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("digest")]
    [InlineData("longer")]
    [InlineData("shorter")]
    [InlineData("not-an-archive")]
    public async Task ARefusedFile_StoresNothing_AndGivesTheTicketBack(string what)
    {
        var body = what switch
        {
            "digest" => TestArchives.Zip(("index.html", "<h1>ho</h1>")),
            "longer" => [.. _file, 0],
            "shorter" => _file[..^1],
            _ => Enumerable.Repeat((byte)'x', _file.Length).ToArray()
        };
        var ticket = what == "not-an-archive" ? Ticket(sizeBytes: body.Length, sha256: TestArchives.Sha256Of(body)) : Ticket();

        await Should.ThrowAsync<Exception>(() => Uploader().UploadAsync(Upload(ticket, body, declaredSize: null), CancellationToken.None));

        _harness.Packages.Rows.ShouldBeEmpty();
        _uses.Released.ShouldBe(["t-1"]);
        _uses.Finished.ShouldBeEmpty();
        _events.ShouldBeEmpty();
    }

    [Fact]
    public async Task AFileOfTheWrongDigest_IsRefusedAsSuch_AndTheSameTicketThenUploadsTheRightFile()
    {
        await Should.ThrowAsync<PackageUploadDigestMismatchException>(() => Uploader().UploadAsync(Upload(Ticket(), TestArchives.Zip(("index.html", "<h1>ho</h1>"))), CancellationToken.None));

        var pushed = await Uploader().UploadAsync(Upload(Ticket(), _file), CancellationToken.None);

        pushed.Package.Version.ShouldBe("1.2.3");
    }

    [Fact]
    public async Task AnAnnouncedSize_OtherThanTheTickets_IsRefusedBeforeTheTicketIsTaken()
    {
        await Should.ThrowAsync<PackageUploadSizeMismatchException>(() => Uploader().UploadAsync(Upload(Ticket(), _file, declaredSize: _file.Length + 1), CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnExpiredTicket_IsRefusedAsExpired_BeforeItIsTaken()
    {
        var expired = Ticket(expiresAt: Now.AddSeconds(-1));

        await Should.ThrowAsync<PackageUploadTicketExpiredException>(() => Uploader().UploadAsync(Upload(expired, _file), CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(8, PushHarness.SpaceId)]
    [InlineData(7, PushHarness.SpaceId + 1)]
    public async Task ATicket_SentAsAnotherUser_OrToAnotherSpace_IsInvalid(int userId, int spaceId)
    {
        var command = Upload(Ticket(), _file);
        command.SpaceId = spaceId;

        await Should.ThrowAsync<PackageUploadTicketInvalidException>(() => Uploader(userId).UploadAsync(command, CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
    }

    [Fact]
    public async Task ATamperedTicket_IsInvalid() => await Should.ThrowAsync<PackageUploadTicketInvalidException>(() => Uploader().UploadAsync(Upload(Ticket()[..^2] + "AA", _file), CancellationToken.None));

    // Removing the release in the pipeline must turn this red: a failed upload would otherwise use up its ticket.
    [Fact]
    public async Task AFailedPush_GivesTheTicketBack_SoTheSameTicketCanUploadAgain()
    {
        await Should.ThrowAsync<Exception>(() => Uploader().UploadAsync(Upload(Ticket(), [1, 2, 3], declaredSize: null), CancellationToken.None));

        _uses.Taken.ShouldBeEmpty("the failed upload gave its ticket back");
    }

    private TicketedPackageUploader Uploader(int userId = 7)
    {
        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.Id).Returns(userId);
        user.SetupGet(u => u.Name).Returns("agent-owner");

        var provenance = new Mock<IRequestProvenanceAccessor>();
        provenance.SetupGet(p => p.Current).Returns(new RequestProvenance(EventIdentityEstablishedWith.SessionCookie, null, "curl/8.7.1"));

        var repository = new Mock<IRepository>();
        repository.Setup(r => r.InsertAsync(It.IsAny<Event>(), It.IsAny<CancellationToken>())).Callback<Event, CancellationToken>((e, _) => _events.Add(e)).Returns(Task.CompletedTask);

        return new TicketedPackageUploader(_codec, _uses, _harness.Service(user.Object), user.Object, provenance.Object, repository.Object, Mock.Of<IUnitOfWork>(), new FixedTime(Now));
    }

    private string Ticket(long? sizeBytes = null, string sha256 = null, DateTimeOffset? expiresAt = null) => _codec.Issue(new PackageUploadTicketPayload
    {
        Id = "t-1",
        UserId = 7,
        ApiKeyId = 12,
        Origin = CallerOrigin.Mcp,
        SpaceId = PushHarness.SpaceId,
        PackageId = "Acme.Web",
        PackageVersion = "1.2.3",
        SizeBytes = sizeBytes ?? _file.Length,
        Sha256 = sha256 ?? TestArchives.Sha256Of(_file),
        ExpiresAt = (expiresAt ?? Now.AddMinutes(10)).ToUnixTimeSeconds()
    });

    private static UploadPackageWithTicketCommand Upload(string ticket, byte[] body, long? declaredSize = -1) => new() { SpaceId = PushHarness.SpaceId, Ticket = ticket, DeclaredSizeBytes = declaredSize == -1 ? body.Length : declaredSize, Content = new MemoryStream(body) };

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>The single-use rule as the Postgres store keeps it: a taken ticket cannot be taken again until it is given back.</summary>
    internal sealed class InMemoryTicketUses : IPackageUploadTicketUses
    {
        public HashSet<string> Taken { get; } = new();

        public List<string> Finished { get; } = new();

        public List<string> Released { get; } = new();

        public Task<bool> TryTakeAsync(PackageUploadTicketPayload ticket, CancellationToken ct) => Task.FromResult(Taken.Add(ticket.Id));

        public Task FinishAsync(PackageUploadTicketPayload ticket, CancellationToken ct)
        {
            Finished.Add(ticket.Id);

            return Task.CompletedTask;
        }

        public Task ReleaseAsync(PackageUploadTicketPayload ticket, CancellationToken ct)
        {
            Released.Add(ticket.Id);
            Taken.Remove(ticket.Id);

            return Task.CompletedTask;
        }
    }
}
