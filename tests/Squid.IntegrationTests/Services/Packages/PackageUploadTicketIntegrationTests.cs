using System.Security.Cryptography;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Enums.Events;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// Integration tier: one-time package upload tickets over the real Postgres schema and the real container wiring. A ticket is taken once
/// (one atomic upsert on <c>package_upload_ticket</c>, each write on its own connection), so two scopes (two DbContexts) or eight racing uploads
/// take it exactly once; a failed upload gives it back with why. The upload runs the real push ingestion (FileSystem store in a temp folder,
/// content dedup), records the event of the caller the ticket was issued to, and the ticket's status (read by its owner only) says what was
/// stored. A page-mode ticket stores the file the page declares, checked against the bytes that arrive.
/// </summary>
public class PackageUploadTicketIntegrationTests : IntegrationTestBase<PackageUploadTicketIntegrationTests>, IDisposable
{
    private const int UserId = 7;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-it-upload-ticket-{Guid.NewGuid():N}");

    public PackageUploadTicketIntegrationTests() : base("PackageUploadTicket", "squid_it_package_upload_ticket", Register)
    {
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-upload-ticket-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
    }

    void IDisposable.Dispose()
    {
        Dispose();

        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // ── Single use ──────────────────────────────────────────────────────────

    [Fact]
    public async Task ATicket_IsTakenOnce_AcrossTwoScopes_GivenBack_ThenKeptForGood()
    {
        var ticket = Payload(spaceId: 1, sha: new string('a', 64));

        await Run<IPackageUploadTicketRecords>(r => r.RecordIssuedAsync(ticket, CancellationToken.None));

        (await TakeAsync(ticket)).ShouldBeTrue();
        (await TakeAsync(ticket)).ShouldBeFalse("another scope, another DbContext and connection: the row already holds it");

        await Run<IPackageUploadTicketUses>(u => u.ReleaseAsync(ticket, "refused", CancellationToken.None));

        (await TakeAsync(ticket)).ShouldBeTrue("a failed upload gives its ticket back");

        await Run<IPackageUploadTicketUses>(u => u.FinishAsync(ticket, new BuiltInPackageVersionDto { Version = "1.0.0", SizeBytes = 10, Sha256 = new string('a', 64) }, CancellationToken.None));
        await Run<IPackageUploadTicketUses>(u => u.ReleaseAsync(ticket, "late", CancellationToken.None));

        (await TakeAsync(ticket)).ShouldBeFalse("a finished ticket is never given back");

        var status = await StatusAsync(ticket.Id);

        (status.State, status.Version, status.Error, status.IsUploading).ShouldBe((PackageUploadTicketState.Uploaded, "1.0.0", (string)null, false));
    }

    // A ticket issued by the previous version has no row: its first upload writes it, and it is single-use all the same.
    [Fact]
    public async Task ATicketIssuedBeforeItsRecordExisted_IsTakenOnce_AndGetsAStatus()
    {
        var ticket = Payload(spaceId: 1, sha: new string('d', 64));

        (await TakeAsync(ticket)).ShouldBeTrue();
        (await TakeAsync(ticket)).ShouldBeFalse();

        (await StatusAsync(ticket.Id)).IsUploading.ShouldBeTrue();
    }

    [Fact]
    public async Task EightRacingUploads_TakeATicketExactlyOnce()
    {
        var ticket = Payload(spaceId: 1, sha: new string('b', 64));
        using var start = new ManualResetEventSlim(false);

        var racers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () => { start.Wait(); return await TakeAsync(ticket); })).ToList();

        start.Set();

        (await Task.WhenAll(racers)).Count(taken => taken).ShouldBe(1);
    }

    // Rows go a day after their ticket expired (when a ticket is issued), never sooner: an expired ticket is refused by its signature check first.
    [Fact]
    public async Task ATicketRow_IsPurged_ADayAfterItsTicketExpired_WhenAnotherIsIssued()
    {
        var old = Payload(spaceId: 1, sha: new string('c', 64), expiresAt: DateTimeOffset.UtcNow.AddDays(-2));
        var recent = Payload(spaceId: 1, sha: new string('c', 64), expiresAt: DateTimeOffset.UtcNow.AddHours(-1));

        await Run<IPackageUploadTicketRecords>(r => r.RecordIssuedAsync(old, CancellationToken.None));
        await Run<IPackageUploadTicketRecords>(r => r.RecordIssuedAsync(recent, CancellationToken.None));
        await Run<IPackageUploadTicketRecords>(r => r.RecordIssuedAsync(Payload(spaceId: 1, sha: new string('c', 64)), CancellationToken.None));

        (await StatusAsync(old.Id)).ShouldBeNull();
        (await StatusAsync(recent.Id)).IsExpired.ShouldBeTrue("expired an hour ago: still read, and says so");
    }

    // For one release: a ticket the previous release took (its single-use row in idempotency_record) is refused as used, not stored again.
    [Fact]
    public async Task ATicketThePreviousReleaseTook_IsRefusedAsUsed()
    {
        var ticket = Payload(spaceId: 1, sha: new string('f', 64));

        await ExecuteAsync($"INSERT INTO idempotency_record (user_id, api_key_id, space_id, message_type, idempotency_key, request_hash, status, locked_until) VALUES ({UserId}, 12, 1, '{PostgresPackageUploadTickets.LegacyUsesMessageType}', '{ticket.Id}', '{new string('f', 64)}', 2, now())");

        (await TakeAsync(ticket)).ShouldBeFalse();
        (await StatusAsync(ticket.Id)).ShouldBeNull("no row was written for it");
    }

    // An upload still marked running well past its ticket's expiry died with its server: its status says interrupted, and expired.
    [Theory]
    [InlineData(-20, true)]
    [InlineData(-5, false)]
    public async Task AnUploadStillRunningLongPastExpiry_ReadsAsInterrupted(int expiredMinutesAgo, bool interrupted)
    {
        var ticket = Payload(spaceId: 1, sha: new string('9', 64), expiresAt: DateTimeOffset.UtcNow.AddMinutes(expiredMinutesAgo));

        (await TakeAsync(ticket)).ShouldBeTrue();

        var status = await StatusAsync(ticket.Id);

        status.UploadStartedDate.ShouldNotBeNull();

        if (interrupted) (status.State, status.IsUploading, status.IsExpired, status.Error).ShouldBe((PackageUploadTicketState.Failed, false, true, PostgresPackageUploadTickets.InterruptedError));
        else (status.State, status.IsUploading, status.IsExpired).ShouldBe((PackageUploadTicketState.Pending, true, false), "an upload that started in time may finish late");
    }

    // ── Status ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnIssuedTicket_IsPending_AndOnlyItsOwnerReadsIt()
    {
        var ticket = Payload(spaceId: 1, sha: new string('e', 64));

        await Run<IPackageUploadTicketRecords>(r => r.RecordIssuedAsync(ticket, CancellationToken.None));

        var status = await StatusAsync(ticket.Id);

        (status.State, status.Mode, status.PackageId, status.SizeBytes, status.Sha256, status.IsExpired, status.IsUploading).ShouldBe((PackageUploadTicketState.Pending, PackageUploadMode.Curl, "Acme.Web", 10L, new string('e', 64), false, false));
        (await Run<IPackageUploadStatusService, PackageUploadTicketStatusDto>(s => s.GetAsync(ticket.Id, UserId + 1, CancellationToken.None))).ShouldBeNull("another user's ticket is not found");
    }

    // ── Upload through the real ingestion ───────────────────────────────────

    [Fact]
    public async Task AnUpload_StoresTheVersionTheTicketNames_AsItsCaller_AndRecordsTheirEvent()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>one</h1>");

        var pushed = await UploadAsync(await IssueAsync(spaceId, file, "1.0.0"), file);

        pushed.Package.Version.ShouldBe("1.0.0");
        pushed.Deduplicated.ShouldBeFalse();

        var row = await Run<IRepository, BuiltInPackage>(r => r.QueryNoTracking<BuiltInPackage>(p => p.SpaceId == spaceId).SingleAsync());
        var recorded = await Run<IRepository, Event>(r => r.QueryNoTracking<Event>(e => e.SpaceId == spaceId).SingleAsync());

        row.PackageId.ShouldBe("Acme.Web");
        row.Sha256.ShouldBe(Sha(file));
        row.PublishedBy.ShouldBe(UserId);
        recorded.Category.ShouldBe(EventCategory.DocumentCreated);
        recorded.UserId.ShouldBe(UserId);
        recorded.ApiKeyId.ShouldBe(12);
        recorded.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.ApiKey);
        recorded.Origin.ShouldBe(CallerOrigin.Mcp);
        recorded.DocumentId.ShouldBe(row.Id);
    }

    [Fact]
    public async Task TheSameContent_UnderASecondTicket_IsDeduplicated_AndTheFirstTicketCannotBeUsedAgain()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>same</h1>");
        var first = await IssueAsync(spaceId, file);

        await UploadAsync(first, file);
        var again = await UploadAsync(await IssueAsync(spaceId, file), file);

        again.Deduplicated.ShouldBeTrue();
        await Should.ThrowAsync<PackageUploadTicketUsedException>(() => UploadAsync(first, file));
        (await Run<IRepository, int>(r => r.QueryNoTracking<BuiltInPackage>(p => p.SpaceId == spaceId).CountAsync())).ShouldBe(1);
    }

    [Fact]
    public async Task AFileOfTheWrongDigest_StoresNothing_AndLeavesTheTicketUsable()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>right</h1>");
        var ticket = await IssueAsync(spaceId, file, "2.0.0");
        var wrong = (byte[])file.Clone();

        wrong[^1] ^= 0xFF;

        await Should.ThrowAsync<PackageUploadDigestMismatchException>(() => UploadAsync(ticket, wrong));

        (await Run<IRepository, int>(r => r.QueryNoTracking<BuiltInPackage>(p => p.SpaceId == spaceId).CountAsync())).ShouldBe(0);

        (await UploadAsync(ticket, file)).Package.Version.ShouldBe("2.0.0");
    }

    [Fact]
    public async Task TheUploaderAndIssuer_ResolveFromTheContainer() => await Run<ITicketedPackageUploader, IPackageUploadTicketIssuer>((uploader, issuer) =>
    {
        uploader.ShouldNotBeNull();
        issuer.ShouldNotBeNull();

        return Task.CompletedTask;
    });

    // One store keeps both sides of a ticket: the uses an upload takes and the record its status reads.
    [Fact]
    public async Task TheUsesAndTheRecords_AreOneStore() => await Run<IPackageUploadTicketUses, IPackageUploadTicketRecords>((uses, records) =>
    {
        uses.ShouldBeOfType<PostgresPackageUploadTickets>();
        records.ShouldBeOfType<PostgresPackageUploadTickets>();

        return Task.CompletedTask;
    });

    [Fact]
    public async Task AStoredUpload_IsUploaded_WithTheVersionTheRulePicked_WhenTheTicketNamedNone()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>ruled</h1>");
        var ticket = await IssueAsync(spaceId, file);

        var pushed = await UploadAsync(ticket, file);
        var status = await StatusAsync(IdOf(ticket));

        status.State.ShouldBe(PackageUploadTicketState.Uploaded);
        status.Version.ShouldBe(pushed.Package.Version);
        status.Version.ShouldNotBeNullOrWhiteSpace("the version rule picked one, and the status reports it");
        (status.SizeBytes, status.Sha256, status.UploadedDate.HasValue).ShouldBe(((long?)file.Length, Sha(file), true));
    }

    // ── Page mode ───────────────────────────────────────────────────────────

    [Fact]
    public async Task APageTicket_StoresTheFileThePageDeclares_AndItsStatusSaysWhatWasStored()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>page</h1>");
        var ticket = await IssuePageAsync(spaceId, "3.0.0");

        (await StatusAsync(IdOf(ticket))).ShouldSatisfyAllConditions(s => s.State.ShouldBe(PackageUploadTicketState.Pending), s => s.Mode.ShouldBe(PackageUploadMode.Page), s => s.SizeBytes.ShouldBeNull(), s => s.Sha256.ShouldBeNull());

        var pushed = await UploadAsync(ticket, file, file.Length, Sha(file));
        var status = await StatusAsync(IdOf(ticket));

        pushed.Package.Version.ShouldBe("3.0.0");
        (status.State, status.Version, status.SizeBytes, status.Sha256).ShouldBe((PackageUploadTicketState.Uploaded, "3.0.0", (long?)file.Length, Sha(file)));
        (await Run<IRepository, BuiltInPackage>(r => r.QueryNoTracking<BuiltInPackage>(p => p.SpaceId == spaceId).SingleAsync())).Sha256.ShouldBe(Sha(file));
    }

    // The page measured one file, but fewer bytes arrived (a cut-off upload): nothing stored, the status says why, the link works again.
    [Fact]
    public async Task APageUpload_CutOff_StoresNothing_IsFailedWithWhy_AndTheSameLinkThenStoresTheFile()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>cut</h1>");
        var ticket = await IssuePageAsync(spaceId, "4.0.0");

        await Should.ThrowAsync<PackageUploadSizeMismatchException>(() => UploadAsync(ticket, file[..^5], file.Length, Sha(file), announceLength: false));

        var failed = await StatusAsync(IdOf(ticket));

        (failed.State, failed.IsUploading).ShouldBe((PackageUploadTicketState.Failed, false));
        failed.Error.ShouldContain("nothing was stored");
        (await Run<IRepository, int>(r => r.QueryNoTracking<BuiltInPackage>(p => p.SpaceId == spaceId).CountAsync())).ShouldBe(0);

        (await UploadAsync(ticket, file, file.Length, Sha(file))).Package.Version.ShouldBe("4.0.0");
        (await StatusAsync(IdOf(ticket))).State.ShouldBe(PackageUploadTicketState.Uploaded);
    }

    [Fact]
    public async Task APageUpload_WithoutItsDeclaration_IsRefused_AndLeavesTheTicketPending()
    {
        var spaceId = await SetUpSpaceAsync();
        var ticket = await IssuePageAsync(spaceId);

        var refused = await Should.ThrowAsync<PackageUploadDeclarationMissingException>(() => UploadAsync(ticket, Zip("x")));
        var status = await StatusAsync(IdOf(ticket));

        (status.State, status.Error, status.IsUploading).ShouldBe((PackageUploadTicketState.Failed, refused.Message, false), "refused before the take: recorded for the agent, the ticket not used up");
        (await UploadAsync(ticket, Zip("x"), Zip("x").Length, Sha(Zip("x")))).Package.ShouldNotBeNull();
    }

    // The ticket alone stores nothing into a page ticket's package: neither without a session nor from another user's; the owner's then does.
    [Fact]
    public async Task APageUpload_StoresOnlyFromTheOwnersSession()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>owner</h1>");
        var ticket = await IssuePageAsync(spaceId, "6.0.0");

        await Should.ThrowAsync<PackageUploadSignInRequiredException>(() => UploadAsync(ticket, file, file.Length, Sha(file), sessionUserId: null));
        await Should.ThrowAsync<PackageUploadSignInRequiredException>(() => UploadAsync(ticket, file, file.Length, Sha(file), sessionUserId: UserId + 1));

        (await Run<IRepository, int>(r => r.QueryNoTracking<BuiltInPackage>(p => p.SpaceId == spaceId).CountAsync())).ShouldBe(0);
        (await StatusAsync(IdOf(ticket))).ShouldSatisfyAllConditions(s => s.State.ShouldBe(PackageUploadTicketState.Failed), s => s.Error.ShouldContain("signed in to Squid"), s => s.IsUploading.ShouldBeFalse("a refused sender never took the ticket"));

        (await UploadAsync(ticket, file, file.Length, Sha(file))).Package.Version.ShouldBe("6.0.0");
    }

    // The wait polls the database: an upload on another scope (another pod) ends it with the stored version.
    [Fact]
    public async Task TheWait_AnswersWhenTheUploadIsStored()
    {
        var spaceId = await SetUpSpaceAsync();
        var file = Zip("<h1>wait</h1>");
        var ticket = await IssuePageAsync(spaceId, "5.0.0");

        var waiting = Run<IPackageUploadStatusService, PackageUploadTicketStatusDto>(s => s.WaitAsync(new Squid.Message.Requests.BuiltInPackages.WaitPackageUploadRequest { TicketId = IdOf(ticket), WaitSeconds = 20 }, UserId, CancellationToken.None));

        await Task.Delay(300);
        await UploadAsync(ticket, file, file.Length, Sha(file));

        var answered = await waiting;

        answered.State.ShouldBeOneOf(PackageUploadTicketState.Uploaded, PackageUploadTicketState.Pending);

        if (answered.State == PackageUploadTicketState.Pending) answered.IsUploading.ShouldBeTrue("the wait answered when the upload started, before it was stored");
        else answered.Version.ShouldBe("5.0.0");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private Task<bool> TakeAsync(PackageUploadTicketPayload ticket) => Run<IPackageUploadTicketUses, bool>(u => u.TryTakeAsync(ticket, CancellationToken.None));

    private static PackageUploadTicketPayload Payload(int spaceId, string sha, DateTimeOffset? expiresAt = null) => new() { Id = Guid.NewGuid().ToString("N"), UserId = UserId, ApiKeyId = 12, SpaceId = spaceId, PackageId = "Acme.Web", SizeBytes = 10, Sha256 = sha, ExpiresAt = (expiresAt ?? DateTimeOffset.UtcNow.AddMinutes(10)).ToUnixTimeSeconds() };

    private Task<PackageUploadTicketStatusDto> StatusAsync(string ticketId) => Run<IPackageUploadStatusService, PackageUploadTicketStatusDto>(s => s.GetAsync(ticketId, UserId, CancellationToken.None));

    private static string IdOf(string ticket) => ticket.Split('.')[1] is var segment ? System.Text.Json.JsonDocument.Parse(Convert.FromBase64String(segment.Replace('-', '+').Replace('_', '/').PadRight(segment.Length + (4 - segment.Length % 4) % 4, '='))).RootElement.GetProperty("jti").GetString() : null;

    // Issued as the codec issues it for an MCP call with key 12 of user 7; the issuer's own binding is covered at the unit tier.
    private Task<string> IssueAsync(int spaceId, byte[] file, string version = null) => IssueAsync(new PackageUploadTicketPayload { Id = Guid.NewGuid().ToString("N"), UserId = UserId, ApiKeyId = 12, Origin = CallerOrigin.Mcp, SpaceId = spaceId, PackageId = "Acme.Web", PackageVersion = version, SizeBytes = file.Length, Sha256 = Sha(file), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds() });

    // A page-mode ticket that names no file: the mode and the feed's limit instead of its size and SHA-256.
    private Task<string> IssuePageAsync(int spaceId, string version = null) => IssueAsync(new PackageUploadTicketPayload { Id = Guid.NewGuid().ToString("N"), UserId = UserId, ApiKeyId = 12, Origin = CallerOrigin.Mcp, SpaceId = spaceId, PackageId = "Acme.Web", PackageVersion = version, Mode = PackageUploadMode.Page, MaxSizeBytes = Squid.Message.Constants.BuiltInFeed.MaxPackageSizeBytes, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds() });

    private async Task<string> IssueAsync(PackageUploadTicketPayload payload)
    {
        await Run<IPackageUploadTicketRecords>(r => r.RecordIssuedAsync(payload, CancellationToken.None));

        return await Run<PackageUploadTicketCodec, string>(codec => Task.FromResult(codec.Issue(payload)));
    }

    // A client that streams without a Content-Length (announceLength false) is checked only as the bytes arrive.
    // A page upload comes from the owner's signed-in session (user 7); other uploads carry none.
    private async Task<PushBuiltInPackageResponseData> UploadAsync(string ticket, byte[] body, long? declaredSize = null, string declaredSha = null, bool announceLength = true, int? sessionUserId = UserId)
    {
        var spaceId = await Run<PackageUploadTicketCodec, int>(codec => Task.FromResult(codec.ReadSigned(ticket).SpaceId));
        var command = new UploadPackageWithTicketCommand { SpaceId = spaceId, Ticket = ticket, DeclaredSizeBytes = announceLength ? body.Length : null, FileSizeBytes = declaredSize, FileSha256 = declaredSha, SessionUserId = sessionUserId, Content = new MemoryStream(body) };

        return await Run<ITicketedPackageUploader, PushBuiltInPackageResponseData>(u => u.UploadAsync(command, CancellationToken.None), b => b.RegisterInstance(new Uploader()).As<ICurrentUser>());
    }

    private async Task<int> SetUpSpaceAsync()
    {
        var store = await Run<IPackageStoreService, Squid.Message.Models.PackageStorage.PackageStoreDto>(s => s.CreateAsync(new CreatePackageStoreCommand { Name = $"Disk-{Guid.NewGuid():N}"[..20], Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = _root } }, CancellationToken.None));

        await Run<IPackageStoreService, Squid.Message.Models.PackageStorage.PackageStoreDto>(s => s.SetDefaultAsync(store.Id, CancellationToken.None));

        var slug = $"s{Guid.NewGuid():N}"[..12];
        var spaceId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var space = new Space { Name = slug, Slug = slug, Json = "{}" };

            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();

            spaceId = space.Id;
        });

        await Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(spaceId, CancellationToken.None));

        return spaceId;
    }

    private Task ExecuteAsync(string sql) => Run<IRepository>(r => r.Database.ExecuteSqlRawAsync(sql));

    private static byte[] Zip(string content)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("index.html");

            entry.LastWriteTime = new DateTimeOffset(2024, 1, 2, 3, 4, 6, TimeSpan.Zero);

            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));

            writer.Write(content);
        }

        return buffer.ToArray();
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private sealed class Uploader : ICurrentUser
    {
        public int? Id => UserId;
        public string Name => "upload-owner";
        public bool IsInternal => false;
    }
}
