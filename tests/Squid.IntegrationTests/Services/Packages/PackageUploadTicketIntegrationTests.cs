using System.Security.Cryptography;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.IntegrationTests.Services.Packages;

/// <summary>
/// Integration tier: one-time package upload tickets over the real Postgres schema and the real container wiring. A ticket is taken once
/// (<c>idempotency_record</c>'s unique scope, each write on its own connection), so two scopes (two DbContexts) or eight racing uploads take it
/// exactly once; a failed upload gives it back. The upload runs the real push ingestion (FileSystem store in a temp folder, content dedup) and
/// records the event of the caller the ticket was issued to.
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

        (await TakeAsync(ticket)).ShouldBeTrue();
        (await TakeAsync(ticket)).ShouldBeFalse("another scope, another DbContext and connection: the row already holds it");

        await Run<IPackageUploadTicketUses>(u => u.ReleaseAsync(ticket, CancellationToken.None));

        (await TakeAsync(ticket)).ShouldBeTrue("a failed upload gives its ticket back");

        await Run<IPackageUploadTicketUses>(u => u.FinishAsync(ticket, CancellationToken.None));
        await Run<IPackageUploadTicketUses>(u => u.ReleaseAsync(ticket, CancellationToken.None));

        (await TakeAsync(ticket)).ShouldBeFalse("a finished ticket is never given back");
        (await ScalarAsync($"SELECT status::bigint AS \"Value\" FROM idempotency_record WHERE message_type = '{PostgresPackageUploadTicketUses.MessageType}' AND idempotency_key = '{ticket.Id}'")).ShouldBe((long)Squid.Message.Enums.Idempotency.IdempotencyRecordStatus.Completed);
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

    [Fact]
    public async Task ATicketRow_IsForgottenByThePurge_OnlyAfterTheRetention()
    {
        var ticket = Payload(spaceId: 1, sha: new string('c', 64));

        await TakeAsync(ticket);

        await Run<IIdempotencyStore>(s => s.PurgeAsync(TimeSpan.FromHours(24), CancellationToken.None));

        (await TakeAsync(ticket)).ShouldBeFalse("the row outlives the ticket's own ten minutes");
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

    // ── Helpers ─────────────────────────────────────────────────────────────

    private Task<bool> TakeAsync(PackageUploadTicketPayload ticket) => Run<IPackageUploadTicketUses, bool>(u => u.TryTakeAsync(ticket, CancellationToken.None));

    private static PackageUploadTicketPayload Payload(int spaceId, string sha) => new() { Id = Guid.NewGuid().ToString("N"), UserId = UserId, ApiKeyId = 12, SpaceId = spaceId, PackageId = "Acme.Web", SizeBytes = 10, Sha256 = sha, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds() };

    // Issued as the codec issues it for an MCP call with key 12 of user 7; the issuer's own binding is covered at the unit tier.
    private Task<string> IssueAsync(int spaceId, byte[] file, string version = null) => Run<PackageUploadTicketCodec, string>(codec => Task.FromResult(codec.Issue(new PackageUploadTicketPayload { Id = Guid.NewGuid().ToString("N"), UserId = UserId, ApiKeyId = 12, Origin = CallerOrigin.Mcp, SpaceId = spaceId, PackageId = "Acme.Web", PackageVersion = version, SizeBytes = file.Length, Sha256 = Sha(file), ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToUnixTimeSeconds() })));

    private async Task<PushBuiltInPackageResponseData> UploadAsync(string ticket, byte[] body)
    {
        var spaceId = await Run<PackageUploadTicketCodec, int>(codec => Task.FromResult(codec.ReadSigned(ticket).SpaceId));
        var command = new UploadPackageWithTicketCommand { SpaceId = spaceId, Ticket = ticket, DeclaredSizeBytes = body.Length, Content = new MemoryStream(body) };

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

    private Task<long> ScalarAsync(string sql) => Run<IRepository, long>(r => r.Database.SqlQueryRaw<long>(sql).SingleAsync());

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
