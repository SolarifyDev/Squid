using System.Data.Common;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Events;

namespace Squid.IntegrationTests.Services.Events;

/// <summary>
/// Request provenance on audit events against real Postgres: the <c>api_key_id</c> migration on a table that already holds events, inserts
/// shaped like the previous release's, and the two emission paths (<see cref="IEventService"/> and the SaveChanges document audit) recording
/// the same provenance from one real <see cref="HttpRequestProvenanceAccessor"/> over an ambient HTTP request.
/// </summary>
[Collection("EventsAudit")]
public class EventProvenanceIntegrationTests : IntegrationTestBase<EventProvenanceIntegrationTests>
{
    private const string MigrationScript = "20261129_record_event_api_key_id.sql";
    private const string OriginMigrationScript = "20261203_add_event_origin.sql";
    private const int KeyOwnerId = 4711;

    public EventProvenanceIntegrationTests() : base("Events", "squid_it_event_provenance")
    {
    }

    [Fact]
    public async Task Migration_AppliesToATableWithEvents_LeavingThemWithoutAKey()
    {
        try
        {
            await ExecuteSqlAsync("ALTER TABLE event DROP COLUMN api_key_id");
            await InsertPreviousReleaseEventAsync(spaceId: 900);
        }
        finally
        {
            // Always re-applied, so a failure above cannot leave this class's database without the column.
            await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript)));
        }

        (await ScalarAsync<long>("SELECT count(*) FROM event WHERE space_id = 900 AND api_key_id IS NULL")).ShouldBe(1, "existing events keep their row and get no key");
        (await ScalarAsync<string>("SELECT is_nullable || ':' || data_type FROM information_schema.columns WHERE table_name = 'event' AND column_name = 'api_key_id'")).ShouldBe("YES:integer");
        (await ScalarAsync<long>("SELECT count(*) FROM information_schema.key_column_usage k JOIN information_schema.table_constraints c ON c.constraint_name = k.constraint_name WHERE c.constraint_type = 'FOREIGN KEY' AND k.table_name = 'event' AND k.column_name = 'api_key_id'")).ShouldBe(0, "a foreign key would block deleting a key and slow every insert");
    }

    [Fact]
    public async Task PreviousReleaseInsert_WithoutApiKeyId_StillWorks_AndReadsBackWithoutAKey()
    {
        await InsertPreviousReleaseEventAsync(spaceId: 901);

        var events = await EventsAsync(901);

        events.Count.ShouldBe(1);
        events[0].ApiKeyId.ShouldBeNull();
        events[0].ApiKeyHint.ShouldBeNull();
        events[0].EstablishedWith.ShouldBe((int)EventIdentityEstablishedWith.SessionCookie);
    }

    [Fact]
    public async Task UserAgentColumn_IsAsLongAsTheSanitizerAllows()
    {
        (await ScalarAsync<int>("SELECT character_maximum_length FROM information_schema.columns WHERE table_name = 'event' AND column_name = 'user_agent'")).ShouldBe(UserAgentSanitizer.MaxLength);
    }

    [Fact]
    public async Task BothEmissionPaths_RecordTheSameProvenance_ForAnApiKeyRequest()
    {
        const int spaceId = 902;
        var keyId = await InsertApiKeyAsync("legacy-provenance-key-value");

        await WithinApiKeyRequestAsync(keyId, "squid-cli/2.1\r\n(darwin)", async () =>
        {
            await RecordThroughEventServiceAsync(spaceId);
            await SaveDocumentAsync(spaceId);
        });

        var events = await EventsAsync(spaceId);

        events.Count.ShouldBe(2, "one event from IEventService, one from the SaveChanges document audit");
        events.ShouldAllBe(e => e.EstablishedWith == (int)EventIdentityEstablishedWith.ApiKey && e.ApiKeyId == keyId && e.UserAgent == "squid-cli/2.1(darwin)" && e.ApiKeyHint == "lega");
        events.Single(e => e.Category == (int)EventCategory.DeploymentQueued).UserId.ShouldBe(KeyOwnerId);
    }

    [Fact]
    public async Task OriginMigration_AppliesToATableWithEvents_LeavingThemUnknown()
    {
        try
        {
            await ExecuteSqlAsync("ALTER TABLE event DROP COLUMN origin");
            await InsertPreviousReleaseEventAsync(spaceId: 905);
        }
        finally
        {
            // Always re-applied, so a failure above cannot leave this class's database without the column.
            await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, OriginMigrationScript)));
        }

        await ExecuteSqlAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, OriginMigrationScript)));

        (await ScalarAsync<long>("SELECT count(*) FROM event WHERE space_id = 905 AND origin IS NULL")).ShouldBe(1, "existing events stay unknown rather than being claimed as non-agent");
        (await ScalarAsync<string>("SELECT is_nullable || ':' || data_type || ':' || coalesce(column_default, 'none') FROM information_schema.columns WHERE table_name = 'event' AND column_name = 'origin'")).ShouldBe("YES:smallint:none");
    }

    [Theory]
    [InlineData(nameof(ApiKeyKind.AiAgent), CallerOrigin.AiAgentKey)]
    [InlineData(nameof(ApiKeyKind.User), CallerOrigin.None)]
    [InlineData(nameof(ApiKeyKind.Bootstrap), CallerOrigin.None)]
    public async Task BothEmissionPaths_RecordTheCallerOrigin(string keyKind, CallerOrigin expected)
    {
        var spaceId = 910 + (int)Enum.Parse<ApiKeyKind>(keyKind);

        await WithinApiKeyRequestAsync(keyId: 1, "agent/1.0", async () =>
        {
            await RecordThroughEventServiceAsync(spaceId);
            await SaveDocumentAsync(spaceId);
        }, keyKind);

        (await ScalarAsync<long>($"SELECT count(*) FROM event WHERE space_id = {spaceId} AND origin = {(short)expected}")).ShouldBe(2, "one event from IEventService, one from the SaveChanges document audit");
    }

    [Fact]
    public async Task OutsideAnHttpRequest_BothPathsRecordNoAgentOrigin()
    {
        const int spaceId = 906;

        await RecordThroughEventServiceAsync(spaceId);
        await SaveDocumentAsync(spaceId);

        (await ScalarAsync<long>($"SELECT count(*) FROM event WHERE space_id = {spaceId} AND origin = {(short)CallerOrigin.None}")).ShouldBe(2);
    }

    [Fact]
    public async Task HostileUserAgent_IsStoredSanitizedAndCut_NeverFailingTheInsert()
    {
        const int spaceId = 903;
        var hostile = "‮" + new string('x', UserAgentSanitizer.MaxLength - 1) + "\U0001F680" + new string('y', 2000) + "\0\u001b";

        await WithinApiKeyRequestAsync(keyId: 1, hostile, () => RecordThroughEventServiceAsync(spaceId));

        var stored = (await EventsAsync(spaceId)).Single().UserAgent;

        stored.ShouldBe(new string('x', UserAgentSanitizer.MaxLength - 1));
    }

    [Fact]
    public async Task OutsideAnHttpRequest_BothPathsRecordServer()
    {
        const int spaceId = 904;

        await RecordThroughEventServiceAsync(spaceId);
        await SaveDocumentAsync(spaceId);

        var events = await EventsAsync(spaceId);

        events.Count.ShouldBe(2);
        events.ShouldAllBe(e => e.EstablishedWith == (int)EventIdentityEstablishedWith.Server && e.ApiKeyId == null && e.UserAgent == null && e.Username == "system");
    }

    private Task RecordThroughEventServiceAsync(int spaceId) => Run<IEventService, IUnitOfWork>(async (events, unitOfWork) =>
    {
        await events.RecordAsync(new RecordEventRequest { Category = EventCategory.DeploymentQueued, SpaceId = spaceId });
        await unitOfWork.SaveChangesAsync();
    });

    private Task SaveDocumentAsync(int spaceId) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(new ProjectGroup { Name = $"Provenance {spaceId}", Slug = $"provenance-{spaceId}", Description = "", SpaceId = spaceId });
        await unitOfWork.SaveChangesAsync();
    });

    private async Task<List<EventDto>> EventsAsync(int spaceId) => (await Run<IEventService, GetEventsResponseData>(events => events.GetEventsAsync(new GetEventsRequest { SpaceId = spaceId, Take = 100 }))).Events;

    /// <summary>Runs <paramref name="body"/> inside an ambient HTTP request authenticated the way the API-key handler authenticates one.</summary>
    private async Task WithinApiKeyRequestAsync(int keyId, string userAgent, Func<Task> body, string keyKind = null)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var context = new DefaultHttpContext { User = ApiKeyPrincipal(keyId, keyKind) };
        context.Request.Headers.UserAgent = userAgent;

        accessor.HttpContext = context;

        try
        {
            await body();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static ClaimsPrincipal ApiKeyPrincipal(int keyId, string keyKind)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, KeyOwnerId.ToString()), new(ClaimTypes.Name, "key-owner"), new(SquidClaimTypes.ApiKeyId, keyId.ToString()) };

        if (keyKind != null) claims.Add(new Claim(SquidClaimTypes.ApiKeyKind, keyKind));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationSchemeConstants.ApiKeyAuthenticationScheme));
    }

    // The previous release's EF insert: every column except api_key_id.
    private Task InsertPreviousReleaseEventAsync(int spaceId) => ExecuteSqlAsync($"INSERT INTO event (category, references_json, space_id, user_id, username, established_with, user_agent, occurred) VALUES ({(int)EventCategory.DocumentCreated}, '{{}}', {spaceId}, 5, 'alice', 1, 'Mozilla/5.0', now())");

    private Task<int> InsertApiKeyAsync(string rawKey) => ScalarAsync<int>($"INSERT INTO user_account_api_key (user_account_id, api_key, description, is_disabled, created_date, last_modified_date) VALUES ({KeyOwnerId}, '{rawKey}', 'provenance', false, now(), now()) RETURNING id");

    private Task<T> ScalarAsync<T>(string sql) => WithCommandAsync(sql, async command => (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T)));

    private Task ExecuteSqlAsync(string sql) => WithCommandAsync(sql, command => command.ExecuteNonQueryAsync());

    private Task<T> WithCommandAsync<T>(string sql, Func<DbCommand, Task<T>> action) => Run<SquidDbContext, T>(async context =>
    {
        var connection = context.Database.GetDbConnection();
        await connection.OpenAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = sql;

        return await action(command);
    });
}
