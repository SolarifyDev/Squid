using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;

namespace Squid.IntegrationTests.Services.OctopusImport;

/// <summary>
/// Integration tier for the persistent Octopus import source map on a REAL isolated Postgres database: the migration's
/// backfill from already-succeeded sessions, idempotent upserts, stale-row filtering on load, the space-scoped advisory
/// lock, and the new nullable release_notes column.
/// </summary>
public class OctopusImportSourceMapIntegrationTests : IntegrationTestBase<OctopusImportSourceMapIntegrationTests>
{
    private const int SpaceId = 7;
    private const string MigrationFile = "20261113_add_octopus_import_source_map.sql";
    private const string CanonicaliseMigrationFile = "20261113_canonicalise_octopus_import_source_ids.sql";
    private const string CreatedOriginMigrationFile = "20261115_add_octopus_import_source_map_created_origin.sql";

    // Synthetic export id suffixes (a real export carries one constant 32-hex value on every id).
    private const string Sfx = "0123456789ABCDEF0123456789ABCDEF";
    private const string OtherSfx = "FEDCBA9876543210FEDCBA9876543210";

    // Same shape OctopusImportSessionService writes into result_json (camelCase, string enums).
    private static readonly JsonSerializerOptions ResultJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public OctopusImportSourceMapIntegrationTests()
        : base("OctopusImportSourceMap", "squid_it_octopus_import_source_map")
    {
    }

    // ── Backfill ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Backfill_FromSucceededSessions_NewestWins_RedactedNameIgnored()
    {
        var older = DateTimeOffset.UtcNow.AddDays(-2);
        var newer = DateTimeOffset.UtcNow.AddDays(-1);

        await Run<SquidDbContext>(async db =>
        {
            await InsertSessionAsync(db, SpaceId, "Succeeded", older, Mapping("Projects-1", "Project", 10, "Created", "Old name"), Mapping("Releases-1", "Release", 20, "Created", "1.0.0"));
            await InsertSessionAsync(db, SpaceId, "Succeeded", newer, Mapping(" projects-1 ", "Project", 11, "Reused", "[redacted]"), Mapping("Feeds-1", "Feed", 30, "Reused", "Docker"));
            await InsertSessionAsync(db, SpaceId + 1, "Succeeded", older, Mapping("Projects-1", "Project", 99, "Created", "Other space"));

            await RunMigrationAsync(db);

            var rows = await LoadRawRowsAsync(db);
            rows.Select(r => $"{r.SpaceId}|{r.SourceType}|{r.SourceId}|{r.DestinationId}|{r.OutcomeState}").ShouldBe([
                $"{SpaceId}|Feed|FEEDS-1|30|Reused",
                $"{SpaceId}|Project|PROJECTS-1|11|Reused",
                $"{SpaceId}|Release|RELEASES-1|20|Created",
                $"{SpaceId + 1}|Project|PROJECTS-1|99|Created"], ignoreOrder: true);
            rows.ShouldAllBe(r => r.Fingerprint == null && r.DetailFingerprint == null && r.LastSessionId != null);
        });
    }

    [Fact]
    public async Task Backfill_SkipsFailedSessions()
    {
        await Run<SquidDbContext>(async db =>
        {
            await InsertSessionAsync(db, SpaceId, "Failed", DateTimeOffset.UtcNow, Mapping("Projects-1", "Project", 10, "Created", "P"));
            await InsertSessionAsync(db, SpaceId, "Importing", DateTimeOffset.UtcNow, Mapping("Projects-2", "Project", 12, "Created", "P2"));
            await InsertSessionAsync(db, SpaceId, "Succeeded", DateTimeOffset.UtcNow, Mapping("Projects-3", "Project", 13, "Failed", "P3"), Mapping("Projects-4", "Project", 0, "Created", "P4"));

            await RunMigrationAsync(db);

            (await LoadRawRowsAsync(db)).ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task Backfill_ReRun_NeverOverwritesALaterConfirmation()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await InsertSessionAsync(db, SpaceId, "Succeeded", DateTimeOffset.UtcNow, Mapping("Releases-1", "Release", 20, "Created", "1.0.0"));
            await provider.UpsertAsync([Row("Release", "Releases-1", 20, "Created", "fp-1")], Guid.NewGuid());

            await RunMigrationAsync(db);

            (await LoadRawRowsAsync(db)).Single().Fingerprint.ShouldBe("fp-1");
        });
    }

    // ── Canonical source ids ─────────────────────────────────────────────────────────────────────

    // Rows backfilled from 1.9.x file sessions carry the export suffix; a later confirm (canonical key) may already have
    // written the twin. After the migration exactly one canonical row per resource remains (newest wins), the stripped
    // suffix is kept as the space's export-source fingerprint, and the loader resolves both spellings.
    [Fact]
    public async Task CanonicaliseMigration_SuffixedBackfill_CollapsesToCanonicalRows_NewestWins_KeepsExportSource()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            var spaceId = await CreateSpaceAsync(db);
            var environmentId = await CreateEnvironmentRowAsync(db, spaceId);
            await InsertSessionAsync(db, spaceId, "Succeeded", DateTimeOffset.UtcNow.AddDays(-3),
                Mapping($"Environments-1-{Sfx}", "Environment", environmentId, "Created", "Production"),
                Mapping($"Projects-1-{Sfx}", "Project", 10, "Created", "Web"),
                Mapping($"deploymentprocess-Projects-1-{Sfx}/step-0", "DeploymentStep", 11, "Created", "Step"),
                Mapping("8f2b6c1e-3a4d-4e5f-9a0b-1c2d3e4f5a6b", "Variable", 12, "Created", "Var"));
            await RunMigrationAsync(db, MigrationFile);
            await InsertRawRowAsync(db, spaceId, "Project", "PROJECTS-1", 99, DateTimeOffset.UtcNow);
            await InsertRawRowAsync(db, spaceId, "Release", $"RELEASES-1-{OtherSfx}", 30, DateTimeOffset.UtcNow.AddDays(-1));
            await InsertRawRowAsync(db, spaceId, "Release", "RELEASES-1", 31, DateTimeOffset.UtcNow.AddDays(-2));

            await RunMigrationAsync(db, CanonicaliseMigrationFile);
            var once = Describe(await LoadRawRowsAsync(db));
            await RunMigrationAsync(db, CanonicaliseMigrationFile);

            Describe(await LoadRawRowsAsync(db)).ShouldBe(once, "the migration must be re-runnable");
            (await LoadRawRowsAsync(db)).Select(r => $"{r.SourceType}|{r.SourceId}|{r.DestinationId}").ShouldBe([
                $"Environment|ENVIRONMENTS-1|{environmentId}",
                "Project|PROJECTS-1|99",
                "DeploymentStep|DEPLOYMENTPROCESS-PROJECTS-1/STEP-0|11",
                "Variable|8F2B6C1E-3A4D-4E5F-9A0B-1C2D3E4F5A6B|12",
                "Release|RELEASES-1|30",
                $"{OctopusImportSourceMapQueries.ExportSourceSourceType}|{Sfx}|{spaceId}",
                $"{OctopusImportSourceMapQueries.ExportSourceSourceType}|{OtherSfx}|{spaceId}"], ignoreOrder: true);

            var prior = await provider.LoadAsync(spaceId);
            prior.TryGet("Environment", $"Environments-1-{Sfx}", out var bySuffixed).ShouldBeTrue();
            prior.TryGet("Environment", "Environments-1", out var byRest).ShouldBeTrue();
            bySuffixed.ShouldBe(byRest);
            prior.ExportSourceIds.ShouldBe([Sfx, OtherSfx], ignoreOrder: true);
        });
    }

    // Rows backfilled from earlier export-file sessions name the export they came from: the suffix their own session's mapping carried.
    // Two exports in one space (non-colliding ids) are told apart per row; a row with a recorded creator, or whose session mapping has
    // no suffix, is left as it is. Re-runnable.
    [Fact]
    public async Task CreatedOriginMigration_BackfillsEachRowsExportFromItsSession_ReRunnable()
    {
        await Run<SquidDbContext>(async db =>
        {
            var spaceId = await CreateSpaceAsync(db);
            await InsertSessionAsync(db, spaceId, "Succeeded", DateTimeOffset.UtcNow.AddDays(-3), Mapping($"Projects-1-{Sfx}", "Project", 10, "Created", "Web"), Mapping($"deploymentprocess-Projects-1-{Sfx}/step-0", "DeploymentStep", 11, "Created", "Step"));
            await InsertSessionAsync(db, spaceId, "Succeeded", DateTimeOffset.UtcNow.AddDays(-2), Mapping($"Projects-2-{OtherSfx}", "Project", 20, "Created", "Api"), Mapping("Feeds-1", "Feed", 30, "Created", "Bare id"));
            await RunMigrationAsync(db, MigrationFile);
            await RunMigrationAsync(db, CanonicaliseMigrationFile);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE octopus_import_source_map SET created_installation_id = 'INST-KEPT' WHERE space_id = {spaceId} AND source_id = 'PROJECTS-2'");

            await RunMigrationAsync(db, CreatedOriginMigrationFile);
            var once = DescribeCreators(await LoadRawRowsAsync(db), spaceId);
            await RunMigrationAsync(db, CreatedOriginMigrationFile);

            DescribeCreators(await LoadRawRowsAsync(db), spaceId).ShouldBe(once, "the migration must be re-runnable");
            once.ShouldBe([
                "DeploymentStep|DEPLOYMENTPROCESS-PROJECTS-1/STEP-0||" + Sfx,
                "Feed|FEEDS-1||",
                "Project|PROJECTS-1||" + Sfx,
                "Project|PROJECTS-2|INST-KEPT|"], ignoreOrder: true);
        });
    }

    // The creator is the import that created (or re-pointed) the row: a later import mapping the same destination keeps it, so a source
    // can tell its own rows from the space origin's; a re-pointed row (its destination re-created) names the new import.
    [Fact]
    public async Task Upsert_KeepsTheCreatingOrigin_UnlessTheRowIsRePointed()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            var spaceId = await CreateSpaceAsync(db);
            var environmentId = await CreateEnvironmentRowAsync(db, spaceId);
            var recreatedId = await CreateEnvironmentRowAsync(db, spaceId);

            await provider.UpsertAsync([Row("Environment", "Environments-1", environmentId, "Created", spaceId: spaceId) with { CreatedExportSourceId = Sfx.ToLowerInvariant() }], Guid.NewGuid());
            await provider.UpsertAsync([Row("Environment", "Environments-1", environmentId, "Reused", spaceId: spaceId) with { CreatedInstallationId = "inst-x" }], Guid.NewGuid());

            (await provider.LoadAsync(spaceId)).TryGet("Environment", "Environments-1", out var kept).ShouldBeTrue();
            (kept.CreatedInstallationId, kept.CreatedExportSourceId).ShouldBe((null, Sfx));

            await provider.UpsertAsync([Row("Environment", "Environments-1", recreatedId, "Created", spaceId: spaceId) with { CreatedInstallationId = "inst-x" }], Guid.NewGuid());

            (await provider.LoadAsync(spaceId)).TryGet("Environment", "Environments-1", out var rePointed).ShouldBeTrue();
            (rePointed.CreatedInstallationId, rePointed.CreatedExportSourceId).ShouldBe(("INST-X", null));
        });
    }

    // Two Octopus servers imported into one space by export file (allowed before canonical ids): their ids collide ("Projects-1" on
    // both). Rows of one canonical id from exports with different suffixes belong to different servers, so none of them may answer for
    // it: all are dropped (the Squid rows stay; a later import matches them as a first import would and never overwrites them).
    // A suffix shared by only one export still collapses onto its canonical twin.
    [Fact]
    public async Task CanonicaliseMigration_SameIdFromTwoExportSources_NeverMerged_AllDropped()
    {
        await Run<SquidDbContext>(async db =>
        {
            var spaceId = await CreateSpaceAsync(db);
            await InsertRawRowAsync(db, spaceId, "Project", $"PROJECTS-1-{Sfx}", 10, DateTimeOffset.UtcNow.AddDays(-2));
            await InsertRawRowAsync(db, spaceId, "Project", $"PROJECTS-1-{OtherSfx}", 20, DateTimeOffset.UtcNow.AddDays(-1));
            await InsertRawRowAsync(db, spaceId, "Project", "PROJECTS-1", 30, DateTimeOffset.UtcNow);
            await InsertRawRowAsync(db, spaceId, "Deployment", $"DEPLOYMENTS-9-{Sfx}", 40, DateTimeOffset.UtcNow.AddDays(-2));
            await InsertRawRowAsync(db, spaceId, "Deployment", $"DEPLOYMENTS-9-{OtherSfx}", 41, DateTimeOffset.UtcNow.AddDays(-1));
            await InsertRawRowAsync(db, spaceId, "Project", $"PROJECTS-2-{OtherSfx}", 50, DateTimeOffset.UtcNow.AddDays(-1));
            var otherSpaceId = await CreateSpaceAsync(db);
            await InsertRawRowAsync(db, otherSpaceId, "Project", $"PROJECTS-1-{Sfx}", 60, DateTimeOffset.UtcNow);

            await RunMigrationAsync(db, CanonicaliseMigrationFile);
            var once = Describe(await LoadRawRowsAsync(db));
            await RunMigrationAsync(db, CanonicaliseMigrationFile);

            Describe(await LoadRawRowsAsync(db)).ShouldBe(once, "the migration must be re-runnable");
            (await LoadRawRowsAsync(db)).Where(r => r.SpaceId == spaceId || r.SpaceId == otherSpaceId).Select(r => $"{r.SpaceId}|{r.SourceType}|{r.SourceId}|{r.DestinationId}").ShouldBe([
                $"{spaceId}|Project|PROJECTS-2|50",
                $"{spaceId}|{OctopusImportSourceMapQueries.ExportSourceSourceType}|{Sfx}|{spaceId}",
                $"{spaceId}|{OctopusImportSourceMapQueries.ExportSourceSourceType}|{OtherSfx}|{spaceId}",
                $"{otherSpaceId}|Project|PROJECTS-1|60",
                $"{otherSpaceId}|{OctopusImportSourceMapQueries.ExportSourceSourceType}|{Sfx}|{otherSpaceId}"], ignoreOrder: true);
        });
    }

    [Fact]
    public async Task Upsert_SuffixedExportId_StoresTheCanonicalId_SoARestLookupHits()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            var spaceId = await CreateSpaceAsync(db);
            var environmentId = await CreateEnvironmentRowAsync(db, spaceId);

            await provider.UpsertAsync([Row("Environment", $"Environments-1-{Sfx}", environmentId, "Created", spaceId: spaceId)], Guid.NewGuid());
            await provider.UpsertAsync([Row("Environment", "environments-1", environmentId, "Reused", spaceId: spaceId)], Guid.NewGuid());

            var stored = (await LoadRawRowsAsync(db)).ShouldHaveSingleItem();
            $"{stored.SourceId}|{stored.OutcomeState}".ShouldBe("ENVIRONMENTS-1|Created");
            (await provider.LoadAsync(spaceId)).TryGet("Environment", "Environments-1", out _).ShouldBeTrue();
        });
    }

    // A row that escaped the migration must not take the whole space's preview down: the newest row wins.
    [Fact]
    public async Task Load_SuffixedAndCanonicalTwin_DoesNotThrow_NewestWins()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            var spaceId = await CreateSpaceAsync(db);
            var older = await CreateEnvironmentRowAsync(db, spaceId);
            var newer = await CreateEnvironmentRowAsync(db, spaceId);
            await InsertRawRowAsync(db, spaceId, "Environment", $"ENVIRONMENTS-1-{Sfx}", newer, DateTimeOffset.UtcNow);
            await InsertRawRowAsync(db, spaceId, "Environment", "ENVIRONMENTS-1", older, DateTimeOffset.UtcNow.AddDays(-1));

            var prior = await provider.LoadAsync(spaceId);

            prior.TryGet("Environment", "Environments-1", out var mapping).ShouldBeTrue();
            mapping.DestinationId.ShouldBe(newer);
        });
    }

    [Fact]
    public async Task Load_ExportSourceRows_ExposedOldestFirst()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            var spaceId = await CreateSpaceAsync(db);
            await InsertRawRowAsync(db, spaceId, OctopusImportSourceMapQueries.ExportSourceSourceType, OtherSfx, spaceId, DateTimeOffset.UtcNow);
            await InsertRawRowAsync(db, spaceId, OctopusImportSourceMapQueries.ExportSourceSourceType, Sfx, spaceId, DateTimeOffset.UtcNow.AddDays(-1));

            (await provider.LoadAsync(spaceId)).ExportSourceIds.ShouldBe([Sfx, OtherSfx]);
            (await provider.LoadAsync(spaceId + 100000)).ExportSourceIds.ShouldBeEmpty();
        });
    }

    // ── Upsert ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Upsert_IsIdempotent()
    {
        var rows = new List<OctopusImportSourceMapRow>
        {
            Row("Release", "Releases-1", 20, "Created", "fp-r"),
            Row("Deployment", "Deployments-1", 30, "Created", "fp-d", "fp-details"),
            Row("Project", "projects-1", 10, "Reused")
        };
        var sessionId = Guid.NewGuid();

        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync(rows, sessionId);
            var first = Describe(await LoadRawRowsAsync(db));

            await provider.UpsertAsync(rows, sessionId);
            var second = Describe(await LoadRawRowsAsync(db));

            second.ShouldBe(first);
            second.Count.ShouldBe(3);
            second.ShouldContain($"{SpaceId}|Project|PROJECTS-1|10|Reused||");
            second.ShouldContain($"{SpaceId}|Deployment|DEPLOYMENTS-1|30|Created|fp-d|fp-details");
        });
    }

    [Fact]
    public async Task Upsert_ReRecordedAsReusedOnSameDestination_StaysCreated_AndNullFingerprintsKeepStored()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync([Row("Deployment", "Deployments-1", 30, "Created", "fp-d", "fp-details")], Guid.NewGuid());

            await provider.UpsertAsync([Row("Deployment", "Deployments-1", 30, "Reused")], Guid.NewGuid());

            Describe(await LoadRawRowsAsync(db)).ShouldBe([$"{SpaceId}|Deployment|DEPLOYMENTS-1|30|Created|fp-d|fp-details"]);
        });
    }

    // A history unit whose task was re-created without details no longer holds them: keeping the stored detail
    // fingerprint would make every later REST fetch skip the details for good.
    [Fact]
    public async Task Upsert_DetailsCleared_ClearsStoredDetailFingerprint_KeepsTheRest()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync([Row("Deployment", "Deployments-1", 30, "Created", "fp-d", "fp-details"), Row("Deployment", "Deployments-2", 31, "Created", "fp-d2", "fp-details2")], Guid.NewGuid());

            await provider.UpsertAsync([Row("Deployment", " deployments-1 ", 30, "Reused", "fp-new") with { DetailsCleared = true }], Guid.NewGuid());

            Describe(await LoadRawRowsAsync(db)).ShouldBe([$"{SpaceId}|Deployment|DEPLOYMENTS-1|30|Created|fp-new|", $"{SpaceId}|Deployment|DEPLOYMENTS-2|31|Created|fp-d2|fp-details2"], ignoreOrder: true);
        });
    }

    [Fact]
    public async Task Upsert_NewDestination_ReplacesOutcomeAndFingerprints()
    {
        var latestSession = Guid.NewGuid();

        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync([Row("Release", "Releases-1", 20, "Created", "fp-old", "fp-old-details")], Guid.NewGuid());

            await provider.UpsertAsync([Row("Release", "Releases-1", 21, "Reused")], latestSession);

            var row = (await LoadRawRowsAsync(db)).Single();
            Describe([row]).ShouldBe([$"{SpaceId}|Release|RELEASES-1|21|Reused||"]);
            row.LastSessionId.ShouldBe(latestSession);
        });
    }

    [Fact]
    public async Task Upsert_ManyRows_SpansBatches_DuplicateKeysLastWins()
    {
        var rows = Enumerable.Range(1, OctopusImportSourceMapDataProvider.UpsertBatchSize * 2 + 1).Select(i => Row("Variable", $"Variables-{i}", i, "Created")).ToList();
        rows.Add(Row("Variable", "variables-1", 5000, "Reused"));

        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync(rows, Guid.NewGuid());

            var stored = await LoadRawRowsAsync(db);
            stored.Count.ShouldBe(OctopusImportSourceMapDataProvider.UpsertBatchSize * 2 + 1);
            stored.Single(r => r.SourceId == "VARIABLES-1").DestinationId.ShouldBe(5000);
        });
    }

    [Fact]
    public async Task Upsert_SameKeyTwiceInOneCall_LastWins()
    {
        // One INSERT ... ON CONFLICT cannot touch the same row twice, so duplicates must collapse before the statement.
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync([Row("Release", "Releases-1", 20, "Created"), Row("Release", " releases-1 ", 21, "Created", "fp-last")], Guid.NewGuid());

            Describe(await LoadRawRowsAsync(db)).ShouldBe([$"{SpaceId}|Release|RELEASES-1|21|Created|fp-last|"]);
        });
    }

    [Theory]
    [InlineData("Release", "Releases-1", 0, "Created")]
    [InlineData("Release", "Releases-1", 20, "Updated")]
    [InlineData("Release", " ", 20, "Created")]
    [InlineData("", "Releases-1", 20, "Created")]
    [InlineData("Release", "Releases-1", 20, "Missing")]
    [InlineData("VariableSecret", "vs:abc", 20, "Created")]
    [InlineData("FeedSecret", "Feeds-1", 20, "Reused")]
    public async Task Upsert_InvalidRow_ThrowsBeforeWriting(string type, string id, int destinationId, string outcome)
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await Should.ThrowAsync<ArgumentException>(() => provider.UpsertAsync([Row("Project", "Projects-1", 10, "Created"), Row(type, id, destinationId, outcome)], Guid.NewGuid()));

            (await LoadRawRowsAsync(db)).ShouldBeEmpty();
        });
    }

    // A secret row is what the last confirmation that touched it said. A confirmation records Missing only for a variable or feed it just
    // CREATED empty, so a Missing after Filled/Superseded on the same destination is a re-created row (a variable deleted in Squid and
    // re-added by a ticked import; its destination is the unchanged variable set) and must be fillable again. A value Squid holds is never
    // at risk: the fill writes only an empty value (compare-and-set).
    [Theory]
    [InlineData("Filled")]
    [InlineData("Superseded")]
    public async Task Upsert_SecretRow_RecordedMissingAgainForARecreatedRow_IsMissingAgain(string terminal)
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync([Row("VariableSecret", "vs:abc", 40, "Missing"), Row("FeedSecret", "Feeds-1", 50, "Missing")], Guid.NewGuid());
            await provider.UpsertAsync([Row("VariableSecret", "vs:abc", 40, terminal), Row("FeedSecret", "Feeds-1", 50, terminal)], Guid.NewGuid());

            Describe(await LoadRawRowsAsync(db)).ShouldBe([$"{SpaceId}|VariableSecret|VS:ABC|40|{terminal}||", $"{SpaceId}|FeedSecret|FEEDS-1|50|{terminal}||"], ignoreOrder: true);

            await provider.UpsertAsync([Row("VariableSecret", "vs:abc", 40, "Missing")], Guid.NewGuid());

            Describe(await LoadRawRowsAsync(db)).ShouldBe([$"{SpaceId}|VariableSecret|VS:ABC|40|Missing||", $"{SpaceId}|FeedSecret|FEEDS-1|50|{terminal}||"], ignoreOrder: true);
        });
    }

    // ── Load ─────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Load_DropsStaleRows()
    {
        await Run<IRepository, IUnitOfWork, IOctopusImportSourceMapDataProvider>(async (repository, unitOfWork, provider) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var environment = await builder.CreateEnvironmentAsync(Unique("Env"));
            var project = await builder.CreateProjectAsync(0);
            var channel = await builder.CreateChannelAsync(project.Id);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0");
            var orphanRelease = await builder.CreateReleaseAsync(project.Id + 1000, channel.Id, "2.0.0");

            await provider.UpsertAsync([
                Row("Environment", "Environments-1", environment.Id, "Created", "fp-env"),
                Row("Environment", "Environments-2", environment.Id + 1000, "Created"),
                Row("Release", "Releases-1", release.Id, "Created", "fp-rel"),
                Row("Release", "Releases-2", release.Id + 1000, "Created"),
                Row("Release", "Releases-3", orphanRelease.Id, "Created"),
                Row("Certificate", "Certificates-1", environment.Id, "Created"),
                Row("Release", "Releases-9", release.Id, "Created", spaceId: SpaceId + 1)], Guid.NewGuid());

            var prior = await provider.LoadAsync(SpaceId);

            prior.Mappings.Count.ShouldBe(3);
            prior.TryGet("Environment", "environments-1", out var environmentMapping).ShouldBeTrue();
            environmentMapping.ShouldBe(new OctopusImportPriorMapping(environment.Id, "Created", "fp-env", null));
            prior.TryGet("Release", "Releases-1", out var releaseMapping).ShouldBeTrue();
            releaseMapping.DestinationId.ShouldBe(release.Id);
            prior.TryGet("Release", "Releases-2", out _).ShouldBeFalse(customMessage: "a row whose destination was deleted must be dropped as stale");
            prior.TryGet("Release", "Releases-3", out _).ShouldBeTrue(customMessage: "a release whose project was deleted is still in Squid: an import that re-creates the project moves it there, never imports it twice");
            prior.TryGet("Certificate", "Certificates-1", out _).ShouldBeFalse(customMessage: "a type with no known table can never be verified, so it is never trusted");
            prior.InstallationId.ShouldBeNull();
        });
    }

    // The narrowed load reads only the named kinds, with the same liveness filter as the whole-space load.
    [Fact]
    public async Task LoadKinds_ReadsOnlyTheNamedKinds_DropsStaleRows()
    {
        await Run<IRepository, IUnitOfWork, IOctopusImportSourceMapDataProvider>(async (repository, unitOfWork, provider) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var environment = await builder.CreateEnvironmentAsync(Unique("Env"));
            var project = await builder.CreateProjectAsync(0);
            var channel = await builder.CreateChannelAsync(project.Id);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id, "1.0.0");

            await provider.UpsertAsync([
                Row("Environment", "Environments-1", environment.Id, "Created"),
                Row("Release", "Releases-1", release.Id, "Created", "fp-rel"),
                Row("Release", "Releases-2", release.Id + 1000, "Created"),
                Row("Release", "Releases-9", release.Id, "Created", spaceId: SpaceId + 1)], Guid.NewGuid());

            var prior = await provider.LoadKindsAsync(SpaceId, ["Release", "Certificate"]);

            prior.Mappings.Keys.ShouldBe([OctopusImportPriorMappings.Key("Release", "Releases-1")], customMessage: "only live rows of the named kinds of this space; an unknown kind is never trusted");
            (await provider.LoadKindsAsync(SpaceId, [])).Mappings.ShouldBeEmpty();
            (await provider.LoadAsync(SpaceId)).Mappings.Count.ShouldBe(2, "the whole-space load is unchanged");
        });
    }

    // Squid deletes never cascade: when an owner row is deleted, every row it owned survives as an orphan, and a configuration
    // map row pointing at such an orphan must be stale too, or the re-created owner would be left empty. History (releases,
    // deployments) stays live while its own row exists: an import that re-creates its owner moves it there instead of importing
    // it a second time.
    [Theory]
    [InlineData("project", "Project", "Channel,VariableSet:project,Variable:project,VariableSecret:project,DeploymentProcess,DeploymentStep,DeploymentAction")]
    [InlineData("library_variable_set", "LibraryVariableSet", "VariableSet:library,Variable:library,VariableSecret:library")]
    [InlineData("lifecycle", "Lifecycle", "LifecyclePhase")]
    [InlineData("channel", "Channel", "")]
    [InlineData("release", "Release", "")]
    [InlineData("environment", "Environment", "")]
    public async Task Load_OwnerDeleted_DropsTheRowsItOwned(string ownerTable, string ownerLabel, string expectedStale)
    {
        await Run<SquidDbContext, IRepository, IUnitOfWork, IOctopusImportSourceMapDataProvider>(async (db, repository, unitOfWork, provider) =>
        {
            var rows = await SeedOwnerGraphAsync(new TestDataBuilder(repository, unitOfWork));
            await provider.UpsertAsync(rows.Values.ToList(), Guid.NewGuid());
            (await provider.LoadAsync(SpaceId)).Mappings.Count.ShouldBe(rows.Count, "every row is live while its owners exist");

            await db.Database.ExecuteSqlRawAsync($"DELETE FROM {ownerTable} WHERE id = {{0}}", rows[ownerLabel].DestinationId);

            var prior = await provider.LoadAsync(SpaceId);
            var stale = rows.Where(pair => pair.Key != ownerLabel && !prior.TryGet(pair.Value.SourceType, pair.Value.SourceId, out _)).Select(pair => pair.Key);
            stale.ShouldBe(expectedStale.Split(',', StringSplitOptions.RemoveEmptyEntries), ignoreOrder: true);
        });
    }

    // A re-import offers the user a child the earlier import created whose Squid row is gone: only the five choosable child kinds are
    // named (never history, never a set, a process or a secret row), and a live row never is.
    [Theory]
    [InlineData("project", "Project", "Channel,Variable:project,DeploymentStep,DeploymentAction")]
    [InlineData("lifecycle", "Lifecycle", "LifecyclePhase")]
    [InlineData("deployment_step", "DeploymentStep", "DeploymentStep,DeploymentAction")]
    [InlineData("variable", "Variable:library", "Variable:library")]
    [InlineData("release", "Release", "")]
    public async Task Load_RowDeletedInSquid_NamesOnlyDeletedRowsOfTheChoosableChildKinds(string table, string deletedLabel, string expectedDeleted)
    {
        await Run<SquidDbContext, IRepository, IUnitOfWork, IOctopusImportSourceMapDataProvider>(async (db, repository, unitOfWork, provider) =>
        {
            var rows = await SeedOwnerGraphAsync(new TestDataBuilder(repository, unitOfWork));
            await provider.UpsertAsync(rows.Values.ToList(), Guid.NewGuid());
            rows.Values.ShouldAllBe(r => !IsDeletedInSquid(provider, r).Result, "nothing is deleted while every row is live");

            await db.Database.ExecuteSqlRawAsync($"DELETE FROM {table} WHERE id = {{0}}", rows[deletedLabel].DestinationId);

            var prior = await provider.LoadAsync(SpaceId);
            rows.Where(pair => prior.IsDeletedInSquid(pair.Value.SourceType, pair.Value.SourceId)).Select(pair => pair.Key).ShouldBe(expectedDeleted.Split(',', StringSplitOptions.RemoveEmptyEntries), ignoreOrder: true);
            (await provider.LoadAsync(SpaceId + 1)).IsDeletedInSquid("DeploymentStep", "Steps-1").ShouldBeFalse("another space's rows are never read");
        });
    }

    private async Task<bool> IsDeletedInSquid(IOctopusImportSourceMapDataProvider provider, OctopusImportSourceMapRow row)
        => (await provider.LoadAsync(row.SpaceId)).IsDeletedInSquid(row.SourceType, row.SourceId);

    // A Squid save that gives a missing secret a value settles only that still-Missing row: terminal rows and other rows stay as they are.
    [Fact]
    public async Task SupersedeMissingSecrets_SettlesOnlyTheNamedMissingRowsOfTheSpace()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await provider.UpsertAsync([
                Row("VariableSecret", "vs:set-in-squid", 601, "Missing"),
                Row("VariableSecret", "vs:filled", 601, "Filled"),
                Row("VariableSecret", "vs:still-empty", 601, "Missing"),
                Row("VariableSecret", "vs:set-in-squid", 601, "Missing", spaceId: SpaceId + 1)
            ], Guid.NewGuid());

            await provider.SupersedeMissingSecretsAsync(SpaceId, "VariableSecret", ["vs:set-in-squid", "vs:filled"]);

            Describe(await LoadRawRowsAsync(db)).ShouldBe([
                $"{SpaceId}|VariableSecret|VS:SET-IN-SQUID|601|Superseded||",
                $"{SpaceId}|VariableSecret|VS:FILLED|601|Filled||",
                $"{SpaceId}|VariableSecret|VS:STILL-EMPTY|601|Missing||",
                $"{SpaceId + 1}|VariableSecret|VS:SET-IN-SQUID|601|Missing||"
            ], ignoreOrder: true);
        });
    }

    [Fact]
    public async Task Load_EmptySpace_ReturnsNoMappings()
    {
        await Run<IOctopusImportSourceMapDataProvider>(async provider =>
        {
            var prior = await provider.LoadAsync(SpaceId);

            prior.Mappings.ShouldBeEmpty();
            prior.InstallationId.ShouldBeNull();
        });
    }

    [Fact]
    public async Task Load_InstallationRow_ExposesInstallationId()
    {
        await Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            var space = new Space { Name = "Imported space", Slug = "imported-space" };
            db.Set<Space>().Add(space);
            await db.SaveChangesAsync();
            var spaceId = space.Id;

            await provider.UpsertAsync([Row(OctopusImportSourceMapQueries.InstallationSourceType, "a1b2c3d4-0000-4000-8000-000000000001", spaceId, "Created", spaceId: spaceId)], Guid.NewGuid());

            (await provider.LoadAsync(spaceId)).InstallationId.ShouldBe("A1B2C3D4-0000-4000-8000-000000000001");
        });
    }

    // ── Deployment preflight read ────────────────────────────────────────────────────────────────

    // The D16 preflight reads only its own set's rows: right space, right types, right destinations, ids as stored (normalised).
    [Fact]
    public async Task GetByDestinations_FiltersBySpaceTypeAndDestination_ReturnsStoredRows()
    {
        await Run<IOctopusImportSourceMapDataProvider>(async provider =>
        {
            await provider.UpsertAsync([
                Row("VariableSet", "variableset-Projects-1", 601, "Created"),
                Row("VariableSecret", "vs:abc", 601, "Missing"),
                Row("VariableSecret", "vs:def", 602, "Filled"),
                Row("VariableSecret", "vs:other-set", 603, "Missing"),
                Row("Variable", "5b0c7d21-0000-4000-8000-000000000101", 601, "Created"),
                Row("VariableSecret", "vs:other-space", 601, "Missing", spaceId: SpaceId + 1)
            ], Guid.NewGuid());

            var rows = await provider.GetByDestinationsAsync(SpaceId, ["VariableSet", "VariableSecret"], [601, 602]);

            rows.Select(r => $"{r.SpaceId}|{r.SourceType}|{r.SourceId}|{r.DestinationId}|{r.OutcomeState}").ShouldBe([
                $"{SpaceId}|VariableSet|VARIABLESET-PROJECTS-1|601|Created",
                $"{SpaceId}|VariableSecret|VS:ABC|601|Missing",
                $"{SpaceId}|VariableSecret|VS:DEF|602|Filled"
            ], ignoreOrder: true);
            (await provider.GetByDestinationsAsync(SpaceId, [], [601])).ShouldBeEmpty();
            (await provider.GetByDestinationsAsync(SpaceId, ["VariableSecret"], [])).ShouldBeEmpty();
        });
    }

    // ── Conflict discovery wiring ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Discover_FromTheContainer_LoadsPriorMappings_AndReleaseKeysOfPriorMappedProjectsOnly()
    {
        await Run<IRepository, IUnitOfWork, ILifetimeScope>(async (repository, unitOfWork, scope) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var mapped = await builder.CreateProjectAsync(0);
            var unmapped = await builder.CreateProjectAsync(0);
            var channel = await builder.CreateChannelAsync(mapped.Id, name: "Main");
            var db = scope.Resolve<SquidDbContext>();
            db.Set<Release>().AddRange(
                new Release { Version = "1.0.0", ProjectId = mapped.Id, ChannelId = channel.Id, SpaceId = SpaceId },
                new Release { Version = "2.0.0", ProjectId = unmapped.Id, ChannelId = channel.Id, SpaceId = SpaceId },
                new Release { Version = "3.0.0", ProjectId = mapped.Id, ChannelId = channel.Id, SpaceId = SpaceId + 1 });
            await db.SaveChangesAsync();

            await scope.Resolve<IOctopusImportSourceMapDataProvider>().UpsertAsync([Row("Project", "Projects-1", mapped.Id, "Created"), Row("Channel", "Channels-1", channel.Id, "Created")], Guid.NewGuid());

            var graph = new OctopusResourceGraph([ReleaseNode("Releases-1", "Projects-1"), ReleaseNode("Releases-2", "Projects-2")], [], [], []) { InstallationId = "Installation-A" };

            var result = await scope.Resolve<IOctopusImportConflictDiscoveryService>().DiscoverAsync(SpaceId, graph);

            result.PriorMappings.TryGet("Project", "Projects-1", out var project).ShouldBeTrue(customMessage: "the container must inject the source-map provider into conflict discovery");
            project.DestinationId.ShouldBe(mapped.Id);
            result.ExistingReleaseKeys.ShouldBe([new OctopusImportReleaseKey(mapped.Id, channel.Id, "1.0.0")]);
            result.HistoryInstallationId.ShouldBe("Installation-A");
        });
    }

    // ── Advisory lock ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AdvisoryLock_SerializesTwoTransactions()
    {
        var firstLocked = new TaskCompletionSource();
        var releaseFirst = new TaskCompletionSource();

        var first = Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await provider.AcquireSpaceLockAsync(SpaceId);
            firstLocked.SetResult();
            await releaseFirst.Task;
            await provider.UpsertAsync([Row("Release", "Releases-1", 20, "Created")], Guid.NewGuid());
            await transaction.CommitAsync();
        });

        await firstLocked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var second = LockAndCountInOwnTransactionAsync(SpaceId);

        await Task.Delay(TimeSpan.FromSeconds(1));
        second.IsCompleted.ShouldBeFalse("the second confirmation must block on the space advisory lock while the first transaction is open");

        releaseFirst.SetResult();
        await first;

        (await second.WaitAsync(TimeSpan.FromSeconds(30))).ShouldBe(1, customMessage: "after the first commit the second caller must see its source-map row — check pg_locks if this times out");
    }

    [Fact]
    public async Task AdvisoryLock_OtherSpace_DoesNotBlock()
    {
        var holderLocked = new TaskCompletionSource();
        var releaseHolder = new TaskCompletionSource();

        var holder = Run<SquidDbContext, IOctopusImportSourceMapDataProvider>(async (db, provider) =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await provider.AcquireSpaceLockAsync(SpaceId);
            holderLocked.SetResult();
            await releaseHolder.Task;
        });

        await holderLocked.Task.WaitAsync(TimeSpan.FromSeconds(30));

        try
        {
            (await LockAndCountInOwnTransactionAsync(SpaceId + 1).WaitAsync(TimeSpan.FromSeconds(10))).ShouldBe(0);
        }
        finally
        {
            releaseHolder.SetResult();
            await holder;
        }
    }

    [Fact]
    public async Task AdvisoryLock_OutsideATransaction_Refuses()
    {
        await Run<IOctopusImportSourceMapDataProvider>(async provider =>
            await Should.ThrowAsync<InvalidOperationException>(() => provider.AcquireSpaceLockAsync(SpaceId)));
    }

    // ── Release notes ────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Release_PersistsReleaseNote()
    {
        await Run<SquidDbContext>(async db =>
        {
            var withNotes = new Release { Version = "1.0.0", ReleaseNote = "Imported from Octopus\nline two", SpaceId = SpaceId };
            var withoutNotes = new Release { Version = "1.0.1", SpaceId = SpaceId };
            db.Set<Release>().AddRange(withNotes, withoutNotes);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            (await db.Set<Release>().AsNoTracking().SingleAsync(r => r.Id == withNotes.Id)).ReleaseNote.ShouldBe("Imported from Octopus\nline two");
            (await db.Set<Release>().AsNoTracking().SingleAsync(r => r.Id == withoutNotes.Id)).ReleaseNote.ShouldBeNull();
            (await db.Database.SqlQueryRaw<string>("SELECT release_notes AS \"Value\" FROM release WHERE id = {0}", withNotes.Id).SingleAsync()).ShouldBe("Imported from Octopus\nline two");
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────────────────────────

    private Task<int> LockAndCountInOwnTransactionAsync(int spaceId)
        => Run<ILifetimeScope, int>(async lifetime =>
        {
            var db = lifetime.Resolve<SquidDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync();
            await lifetime.Resolve<IOctopusImportSourceMapDataProvider>().AcquireSpaceLockAsync(spaceId);
            return await db.Set<OctopusImportSourceMap>().CountAsync();
        });

    private static OctopusResourceNode ReleaseNode(string id, string projectId)
        => new(id, "1.0.0", OctopusResourceKind.Release, OctopusDocumentKind.Release, $"{id}.json", projectId, null, false, new OctopusReleaseDto { Id = id, ProjectId = projectId, Version = "1.0.0" });

    // Every owned kind with its owners, keyed by a test label.
    private static async Task<Dictionary<string, OctopusImportSourceMapRow>> SeedOwnerGraphAsync(TestDataBuilder builder)
    {
        var projectSet = await builder.CreateVariableSetAsync();
        var librarySet = await builder.CreateVariableSetAsync(Squid.Message.Enums.VariableSetOwnerType.LibraryVariableSet);
        var library = await builder.CreateLibraryVariableSetAsync(librarySet.Id, Unique("Library"));
        var process = await builder.CreateDeploymentProcessAsync();
        var project = await builder.CreateProjectAsync(projectSet.Id, process.Id);
        var step = await builder.CreateDeploymentStepAsync(process.Id, 1, "Step");
        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "Action");
        var lifecycle = await builder.CreateLifecycleAsync(Unique("Lifecycle"));
        var phase = await builder.CreateEmptyLifecyclePhaseAsync(lifecycle.Id);
        var environment = await builder.CreateEnvironmentAsync(Unique("Env"));
        var channel = await builder.CreateChannelAsync(project.Id);
        var release = await builder.CreateReleaseAsync(project.Id, channel.Id);
        var deployment = await builder.CreateDeploymentAsync(project.Id, environment.Id, release.Id, 0, channel.Id);

        return new Dictionary<string, OctopusImportSourceMapRow>
        {
            ["Project"] = Row("Project", "Projects-1", project.Id, "Created"),
            ["LibraryVariableSet"] = Row("LibraryVariableSet", "LibraryVariableSets-1", library.Id, "Created"),
            ["Lifecycle"] = Row("Lifecycle", "Lifecycles-1", lifecycle.Id, "Created"),
            ["Environment"] = Row("Environment", "Environments-1", environment.Id, "Created"),
            ["Channel"] = Row("Channel", "Channels-1", channel.Id, "Created"),
            ["VariableSet:project"] = Row("VariableSet", "variableset-Projects-1", projectSet.Id, "Created"),
            ["Variable:project"] = Row("Variable", "Variables-1", (await builder.CreateVariableAsync(projectSet.Id, "Project", "1")).Id, "Created"),
            ["VariableSet:library"] = Row("VariableSet", "variableset-LibraryVariableSets-1", librarySet.Id, "Created"),
            ["Variable:library"] = Row("Variable", "Variables-2", (await builder.CreateVariableAsync(librarySet.Id, "Library", "2")).Id, "Created"),
            ["VariableSecret:project"] = Row("VariableSecret", "vs:project-secret", projectSet.Id, "Missing"),
            ["VariableSecret:library"] = Row("VariableSecret", "vs:library-secret", librarySet.Id, "Missing"),
            ["DeploymentProcess"] = Row("DeploymentProcess", "deploymentprocess-Projects-1", process.Id, "Created"),
            ["DeploymentStep"] = Row("DeploymentStep", "Steps-1", step.Id, "Created"),
            ["DeploymentAction"] = Row("DeploymentAction", "Actions-1", action.Id, "Created"),
            ["LifecyclePhase"] = Row("LifecyclePhase", "Phases-1", phase.Id, "Created"),
            ["Release"] = Row("Release", "Releases-1", release.Id, "Created"),
            ["Deployment"] = Row("Deployment", "Deployments-1", deployment.Id, "Created")
        };
    }

    private static OctopusImportSourceMapRow Row(string type, string id, int destinationId, string outcome, string fingerprint = null, string detailFingerprint = null, int spaceId = SpaceId)
        => new(spaceId, type, id, destinationId, outcome, fingerprint, detailFingerprint);

    private static OctopusImportIdMappingDto Mapping(string sourceId, string sourceType, int destinationId, string outcome, string sourceName)
        => new() { SourceId = sourceId, SourceType = sourceType, SourceName = sourceName, DestinationType = sourceType, DestinationId = destinationId, OutcomeState = Enum.Parse<OctopusImportResourceOutcomeState>(outcome) };

    private static async Task InsertSessionAsync(SquidDbContext db, int spaceId, string state, DateTimeOffset completedAt, params OctopusImportIdMappingDto[] mappings)
    {
        var resultJson = JsonSerializer.Serialize(new OctopusImportSessionResultDto { IdMappings = mappings.ToList() }, ResultJsonOptions);

        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO octopus_import_session (session_id, destination_space_id, owner_user_id, state, result_json, data_version, expires_at, completed_at, last_state_changed_at)
            VALUES ({Guid.NewGuid()}, {spaceId}, 1, {state}, CAST({resultJson} AS jsonb), {Guid.NewGuid().ToByteArray()}, {completedAt.AddDays(1)}, {completedAt}, {completedAt})
            """);
    }

    // Re-runs the real migration file: proves the backfill and that the whole script is safely re-runnable.
    private static async Task RunMigrationAsync(SquidDbContext db, string file = MigrationFile)
    {
        var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, file));
        var connection = db.Database.GetDbConnection();

        if (connection.State != System.Data.ConnectionState.Open)
            await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> CreateSpaceAsync(SquidDbContext db)
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var space = new Space { Name = $"Imp {suffix}", Slug = $"imp-{suffix}" };
        db.Set<Space>().Add(space);
        await db.SaveChangesAsync();

        return space.Id;
    }

    private static async Task<int> CreateEnvironmentRowAsync(SquidDbContext db, int spaceId)
    {
        var environment = new Squid.Core.Persistence.Entities.Deployments.Environment { Name = Unique("Env"), Slug = $"env-{Guid.NewGuid():N}", SpaceId = spaceId };
        db.Set<Squid.Core.Persistence.Entities.Deployments.Environment>().Add(environment);
        await db.SaveChangesAsync();

        return environment.Id;
    }

    // Bypasses the provider (which canonicalises) to plant rows as earlier code or the backfill left them.
    private static Task InsertRawRowAsync(SquidDbContext db, int spaceId, string type, string id, int destinationId, DateTimeOffset modified)
        => db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO octopus_import_source_map (space_id, source_type, source_id, destination_id, outcome_state, created_date, last_modified_date) VALUES ({spaceId}, {type}, {id}, {destinationId}, 'Created', {modified}, {modified})");

    private static Task<List<OctopusImportSourceMap>> LoadRawRowsAsync(SquidDbContext db)
        => db.Set<OctopusImportSourceMap>().AsNoTracking().ToListAsync();

    private static List<string> Describe(IEnumerable<OctopusImportSourceMap> rows)
        => rows.Select(r => $"{r.SpaceId}|{r.SourceType}|{r.SourceId}|{r.DestinationId}|{r.OutcomeState}|{r.Fingerprint}|{r.DetailFingerprint}").Order().ToList();

    private static List<string> DescribeCreators(IEnumerable<OctopusImportSourceMap> rows, int spaceId)
        => rows.Where(r => r.SpaceId == spaceId && r.SourceType != OctopusImportSourceMapQueries.ExportSourceSourceType).Select(r => $"{r.SourceType}|{r.SourceId}|{r.CreatedInstallationId}|{r.CreatedExportSourceId}").Order().ToList();

    private static string Unique(string value) => $"{value} {Guid.NewGuid():N}";
}
