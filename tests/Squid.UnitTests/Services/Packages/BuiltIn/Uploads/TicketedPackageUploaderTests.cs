using System.IO;
using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Commands.Apps;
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
[Collection("BuiltInStaging")]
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
        _uses.Stored.ShouldHaveSingleItem().Version.ShouldBe("1.2.3", "the ticket's record learns what was stored");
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
    public async Task ATamperedTicket_IsInvalid() => await Should.ThrowAsync<PackageUploadTicketInvalidException>(() => Uploader().UploadAsync(Upload(Tampered(Ticket()), _file), CancellationToken.None));

    private static string Tampered(string ticket)
    {
        var middle = ticket.Length / 2;

        return ticket[..middle] + (ticket[middle] == 'A' ? 'B' : 'A') + ticket[(middle + 1)..];
    }

    // Removing the release in the pipeline must turn this red: a failed upload would otherwise use up its ticket.
    [Fact]
    public async Task AFailedPush_GivesTheTicketBack_SoTheSameTicketCanUploadAgain()
    {
        await Should.ThrowAsync<Exception>(() => Uploader().UploadAsync(Upload(Ticket(), [1, 2, 3], declaredSize: null), CancellationToken.None));

        _uses.Taken.ShouldBeEmpty("the failed upload gave its ticket back");
    }

    // ── Page mode: a ticket that names no file takes the file the page declares ──

    [Fact]
    public async Task APageTicket_StoresTheFileThePageDeclares_AndRecordsWhatWasStored()
    {
        var pushed = await Uploader().UploadAsync(Declared(Upload(PageTicket(), _file), _file.Length, TestArchives.Sha256Of(_file).ToUpperInvariant()), CancellationToken.None);

        pushed.Package.Sha256.ShouldBe(TestArchives.Sha256Of(_file));
        pushed.Package.SizeBytes.ShouldBe(_file.Length);
        _uses.Stored.ShouldHaveSingleItem().Sha256.ShouldBe(TestArchives.Sha256Of(_file));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(100L, null)]
    [InlineData(null, "sha")]
    [InlineData(100L, "not-hex")]
    [InlineData(0L, "sha")]
    [InlineData(-5L, "sha")]
    public async Task APageUpload_ThatDoesNotDeclareTheFile_IsRefused_BeforeTheTicketIsTaken(long? size, string sha)
    {
        var command = Declared(Upload(PageTicket(), _file), size, sha == "sha" ? TestArchives.Sha256Of(_file) : sha);

        await Should.ThrowAsync<PackageUploadDeclarationMissingException>(() => Uploader().UploadAsync(command, CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
    }

    [Fact]
    public async Task APageUpload_DeclaringMoreThanTheTicketsLimit_IsRefusedAsTooLarge_BeforeTheTicketIsTaken()
    {
        var command = Declared(Upload(PageTicket(maxSizeBytes: _file.Length - 1), _file, declaredSize: null), _file.Length, TestArchives.Sha256Of(_file));

        await Should.ThrowAsync<PackageTooLargeException>(() => Uploader().UploadAsync(command, CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
    }

    // The page measured one file; the bytes that arrived are another (cut off, or changed on the way): nothing is stored and the status says why.
    [Theory]
    [InlineData("digest")]
    [InlineData("truncated")]
    public async Task APageUpload_WhoseBytesAreNotTheDeclaredFile_StoresNothing_AndRecordsWhy(string what)
    {
        var body = what == "digest" ? TestArchives.Zip(("index.html", "<h1>ho</h1>")) : _file[..^10];

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => Uploader().UploadAsync(Declared(Upload(PageTicket(), body, declaredSize: null), _file.Length, TestArchives.Sha256Of(_file)), CancellationToken.None));

        refused.ShouldBeOfType(what == "digest" ? typeof(PackageUploadDigestMismatchException) : typeof(PackageUploadSizeMismatchException));
        _harness.Packages.Rows.ShouldBeEmpty();
        _uses.Errors.ShouldBe([refused.Message]);
    }

    [Fact]
    public async Task APageUpload_WhoseContentLengthIsNotTheDeclaredSize_IsRefusedBeforeTheTicketIsTaken()
    {
        await Should.ThrowAsync<PackageUploadSizeMismatchException>(() => Uploader().UploadAsync(Declared(Upload(PageTicket(), _file, declaredSize: _file.Length + 1), _file.Length, TestArchives.Sha256Of(_file)), CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
    }

    // A page ticket binds no digest, so the ticket alone (seen by the agent) stores nothing: only its owner's signed-in session does.
    [Theory]
    [InlineData(null)]
    [InlineData(8)]
    public async Task APageUpload_WithoutTheOwnersSession_IsRefused_BeforeTheTicketIsTaken(int? sessionUserId)
    {
        var command = Declared(Upload(PageTicket(), _file), _file.Length, TestArchives.Sha256Of(_file), sessionUserId);

        await Should.ThrowAsync<PackageUploadSignInRequiredException>(() => Uploader().UploadAsync(command, CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
        _harness.Packages.Rows.ShouldBeEmpty();
    }

    // Refused before a byte is read: the ticket is not taken, and its status learns why (so the agent's wait can say it).
    [Theory]
    [InlineData("no session")]
    [InlineData("no declaration")]
    [InlineData("too large")]
    [InlineData("content length")]
    public async Task ARefusalBeforeTheTake_IsRecordedOnTheTicket_WithoutUsingItUp(string what)
    {
        var command = what switch
        {
            "no session" => Declared(Upload(PageTicket(), _file), _file.Length, TestArchives.Sha256Of(_file), sessionUserId: null),
            "no declaration" => Declared(Upload(PageTicket(), _file), null, null),
            "too large" => Declared(Upload(PageTicket(maxSizeBytes: 1), _file, declaredSize: null), _file.Length, TestArchives.Sha256Of(_file)),
            _ => Upload(Ticket(), _file, declaredSize: _file.Length + 1)
        };

        var refused = await Should.ThrowAsync<InvalidOperationException>(() => Uploader().UploadAsync(command, CancellationToken.None));

        _uses.Refusals.ShouldBe([refused.Message]);
        _uses.Taken.ShouldBeEmpty();
    }

    // A page ticket that names its file (the agent knew size and SHA-256) is bound by its digest like a curl one: no session needed.
    [Fact]
    public async Task APageTicketThatNamesItsFile_NeedsNoSession()
    {
        var ticket = _codec.Issue(new PackageUploadTicketPayload { Id = "t-1", UserId = 7, ApiKeyId = 12, Origin = CallerOrigin.Mcp, SpaceId = PushHarness.SpaceId, PackageId = "Acme.Web", PackageVersion = "1.2.3", Mode = Squid.Message.Enums.BuiltInPackages.PackageUploadMode.Page, SizeBytes = _file.Length, Sha256 = TestArchives.Sha256Of(_file), ExpiresAt = Now.AddMinutes(10).ToUnixTimeSeconds() });

        (await Uploader().UploadAsync(Upload(ticket, _file), CancellationToken.None)).Package.Version.ShouldBe("1.2.3");
    }

    // Pin: a ticket that names its file (curl, or page mode with size and SHA-256) never looks at what an upload declares.
    [Fact]
    public async Task ATicketThatNamesItsFile_IgnoresWhatTheUploadDeclares()
    {
        var pushed = await Uploader().UploadAsync(Declared(Upload(Ticket(), _file), 1, new string('0', 64)), CancellationToken.None);

        pushed.Package.Version.ShouldBe("1.2.3");
    }

    [Theory]
    [InlineData("io", TicketedPackageUploader.BrokeOff)]
    [InlineData("cancelled", TicketedPackageUploader.BrokeOff)]
    [InlineData("refused", "The upload is 1 bytes but the ticket is for a file of 2 bytes; nothing was stored")]
    [InlineData("disk full", "The file arrived, but Squid could not keep it: no space is left on the disk.")]
    [InlineData("unexpected", TicketedPackageUploader.ServerFault)]
    [InlineData("not squids", TicketedPackageUploader.ServerFault)]
    public void AFailure_IsRecordedInSquidsOwnWords_NeverAnUnexpectedErrorsText(string kind, string expected)
    {
        Exception exception = kind switch
        {
            "io" => new IOException("Unexpected end of request content."),
            "cancelled" => new OperationCanceledException(),
            "disk full" => new UploadedFileNotKeptException(new IOException("/secret-folder", 28)),
            "refused" => new PackageUploadSizeMismatchException(2, 1),
            "not squids" => new InvalidOperationException("Sequence contains no elements (from the database driver)"),
            _ => new NullReferenceException("connection string Host=db;Password=secret")
        };

        TicketedPackageUploader.FailureOf(exception).ShouldBe(expected);
    }

    // ── A ticket of an app ──

    [Fact]
    public async Task AnAppsTicket_StoresAVersionUploadedThroughTheApp()
    {
        var pushed = await Uploader().UploadForAppAsync(UploadForApp(Ticket(projectId: 12), _file), _ => Task.FromResult("acme.web"), CancellationToken.None);

        (pushed.Package.PackageId, pushed.Package.Version, pushed.Package.Source).ShouldBe(("Acme.Web", "1.2.3", "app"));
        _uses.Finished.ShouldBe(["t-1"]);
    }

    [Theory]
    [InlineData(0, 12)]
    [InlineData(13, 12)]
    public async Task ATicketOfSomethingElse_IsNoTicketOfTheApp(int issuedFor, int projectId)
    {
        await Should.ThrowAsync<PackageUploadTicketInvalidException>(() => Uploader().UploadForAppAsync(UploadForApp(Ticket(projectId: issuedFor), _file, projectId), _ => Task.FromResult("Acme.Web"), CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
    }

    [Fact]
    public async Task AnAppsTicket_IsNoTicketOfTheSpacesPackages()
    {
        await Should.ThrowAsync<PackageUploadTicketInvalidException>(() => Uploader().UploadAsync(Upload(Ticket(projectId: 12), _file), CancellationToken.None));

        _harness.Packages.Rows.ShouldBeEmpty();
    }

    // What was true when the ticket was issued may not be any more: nothing is read, the ticket's status says why, and it can be used once it is true again.
    [Fact]
    public async Task AnAppThatMayNotUploadAnyMore_IsRefusedBeforeTheTicketIsTaken_AndTheStatusSaysWhy()
    {
        Task<string> UsedElsewhere(CancellationToken _) => throw new Squid.Core.Services.Apps.Exceptions.AppUploadRefusedException("Shop", Squid.Message.Models.Apps.AppUploadRefusals.UsedElsewhere);

        await Should.ThrowAsync<Squid.Core.Services.Apps.Exceptions.AppUploadRefusedException>(() => Uploader().UploadForAppAsync(UploadForApp(Ticket(projectId: 12), _file), UsedElsewhere, CancellationToken.None));
        await Should.ThrowAsync<PackageUploadTicketInvalidException>(() => Uploader().UploadForAppAsync(UploadForApp(Ticket(projectId: 12), _file), _ => Task.FromResult("Acme.Api"), CancellationToken.None));

        _uses.Taken.ShouldBeEmpty();
        _uses.Refusals[0].ShouldContain("also used elsewhere");
        _harness.Packages.Rows.ShouldBeEmpty();
    }

    private static UploadAppVersionWithTicketCommand UploadForApp(string ticket, byte[] body, int projectId = 12) => new() { SpaceId = PushHarness.SpaceId, ProjectId = projectId, Ticket = ticket, DeclaredSizeBytes = body.Length, Content = new MemoryStream(body) };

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

    private string Ticket(long? sizeBytes = null, string sha256 = null, DateTimeOffset? expiresAt = null, int projectId = 0) => _codec.Issue(new PackageUploadTicketPayload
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
        ExpiresAt = (expiresAt ?? Now.AddMinutes(10)).ToUnixTimeSeconds(),
        ProjectId = projectId
    });

    private string PageTicket(long maxSizeBytes = Squid.Message.Constants.BuiltInFeed.MaxPackageSizeBytes) => _codec.Issue(new PackageUploadTicketPayload
    {
        Id = "t-1",
        UserId = 7,
        ApiKeyId = 12,
        Origin = CallerOrigin.Mcp,
        SpaceId = PushHarness.SpaceId,
        PackageId = "Acme.Web",
        PackageVersion = "1.2.3",
        Mode = Squid.Message.Enums.BuiltInPackages.PackageUploadMode.Page,
        MaxSizeBytes = maxSizeBytes,
        ExpiresAt = Now.AddMinutes(10).ToUnixTimeSeconds()
    });

    // As the upload page sends it: the measured file, from the signed-in session of the ticket's owner (user 7) unless told otherwise.
    private static UploadPackageWithTicketCommand Declared(UploadPackageWithTicketCommand command, long? sizeBytes, string sha256, int? sessionUserId = 7)
    {
        command.FileSizeBytes = sizeBytes;
        command.FileSha256 = sha256;
        command.SessionUserId = sessionUserId;

        return command;
    }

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

        public List<BuiltInPackageVersionDto> Stored { get; } = new();

        public List<string> Errors { get; } = new();

        public List<string> Refusals { get; } = new();

        public Task<bool> TryTakeAsync(PackageUploadTicketPayload ticket, CancellationToken ct) => Task.FromResult(Taken.Add(ticket.Id));

        public Task FinishAsync(PackageUploadTicketPayload ticket, BuiltInPackageVersionDto stored, CancellationToken ct)
        {
            Finished.Add(ticket.Id);
            Stored.Add(stored);

            return Task.CompletedTask;
        }

        public Task RecordRefusalAsync(PackageUploadTicketPayload ticket, string error, CancellationToken ct)
        {
            Refusals.Add(error);

            return Task.CompletedTask;
        }

        public Task ReleaseAsync(PackageUploadTicketPayload ticket, string error, CancellationToken ct)
        {
            Released.Add(ticket.Id);
            Errors.Add(error);
            Taken.Remove(ticket.Id);

            return Task.CompletedTask;
        }
    }
}
