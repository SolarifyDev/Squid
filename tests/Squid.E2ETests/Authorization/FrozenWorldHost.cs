using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using Autofac;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Squid.Api.OpenApi;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Plans;
using Squid.E2ETests.Infrastructure;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Models.Authorization;

namespace Squid.E2ETests.Authorization;

/// <summary>The real API host started on an installation that already holds the frozen world, whose callers can sign in.</summary>
public sealed class FrozenWorldHost : ApiHostE2EFixture<FrozenWorldHost>
{
    private const string Password = "frozen-world-password";

    // The world brings its own spaces, teams and users.
    private const string EmptyEveryTable = "DO $$ DECLARE t record; BEGIN FOR t IN SELECT tablename FROM pg_tables WHERE schemaname = 'public' AND tablename <> 'schemaversions' LOOP EXECUTE 'TRUNCATE TABLE ' || quote_ident(t.tablename) || ' CASCADE'; END LOOP; END $$;";

    private readonly ConcurrentDictionary<string, string> _tokens = new();

    /// <summary>While true a message stops right before its handler, so a request that is allowed changes nothing either.</summary>
    public HaltSwitch Halt { get; } = new();

    public string ConnectionString { get; private set; }

    public string KeyOfDisabledOwner { get; private set; }

    /// <summary>A sign-in made while the account was still enabled.</summary>
    public string SignInOfDisabledOwner { get; private set; }

    protected override async Task OnInitializedAsync()
    {
        await SqlAsync(EmptyEveryTable).ConfigureAwait(false);
        await Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope)).ConfigureAwait(false);
        await Run<SquidDbContext>(PutWorldIntoDatabaseAsync).ConfigureAwait(false);

        await base.OnInitializedAsync().ConfigureAwait(false);

        await LetCallersSignInAsync().ConfigureAwait(false);

        await AddDisabledOwnerAsync().ConfigureAwait(false);
    }

    public IReadOnlySet<int> ProcessIds { get; private set; }
    public IReadOnlyDictionary<int, int> StepProcesses { get; private set; }

    protected override void RegisterHostOverrides(ContainerBuilder builder)
    {
        builder.Register(_ => new HaltingDryRunScope(Halt)).As<IDryRunScope>().InstancePerLifetimeScope();
        builder.RegisterDecorator<ObservedScope, IResourceScopeContext>();
    }

    // AuthorizationSpecification enters a frame only after the message passes authorization.
    // Record it on this response so concurrent requests and later business failures cannot mask that decision.
    internal const string AuthorizedMessageHeader = "X-Test-Authorized-Message";

    private sealed class ObservedScope(IResourceScopeContext inner, IHttpContextAccessor accessor) : IResourceScopeContext
    {
        public void Enter(object message, ResourceScopeFrame frame)
        {
            inner.Enter(message, frame);
            if (accessor.HttpContext?.Response is not { HasStarted: false } response) return;
            var name = message.GetType().Name;
            response.OnStarting(() =>
            {
                response.Headers[AuthorizedMessageHeader] = name;
                return Task.CompletedTask;
            });
        }

        public void Exit(object message) => inner.Exit(message);
    }

    public IReadOnlyList<HttpRoute> Routes()
    {
        var messages = Services.GetRequiredService<OperationMessages>();
        var json = Services.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;

        return Descriptions().Select(description => new HttpRoute(description.HttpMethod, description.RelativePath, messages.Resolve(description)?.Type, description.ParameterDescriptions.ToList(), json)).ToList();
    }

    public IEnumerable<ApiDescription> Descriptions() => Services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items.SelectMany(group => group.Items);

    /// <summary>Signs the caller in and sends the request; a caller who is not signed in sends it bare.</summary>
    public async Task<HttpResponseMessage> SendAsync(FrozenCaller caller, HttpRequestMessage request)
    {
        if (!caller.IsUnidentified) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenOfAsync(caller).ConfigureAwait(false));

        return await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
    }

    /// <summary>How many rows each table holds and a hash of all of them. The heartbeat of the running server is left out: it writes a row every few seconds.</summary>
    public async Task<Dictionary<string, string>> FingerprintAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync().ConfigureAwait(false);

        var tables = await ReadAsync(connection, "SELECT table_name, '' FROM information_schema.tables WHERE table_schema = 'public' AND table_type = 'BASE TABLE' AND table_name <> 'server_replica'").ConfigureAwait(false);
        var eachTable = tables.Keys.Select(table => $"SELECT '{table}', count(*) || ' rows, ' || md5(coalesce(string_agg(t::text, '|' ORDER BY t::text), '')) FROM \"{table}\" t");

        return await ReadAsync(connection, string.Join(" UNION ALL ", eachTable)).ConfigureAwait(false);
    }

    private static async Task<Dictionary<string, string>> ReadAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);

        var rows = new Dictionary<string, string>();

        while (await reader.ReadAsync().ConfigureAwait(false)) rows[reader.GetString(0)] = reader.GetString(1);

        return rows;
    }

    private async Task PutWorldIntoDatabaseAsync(SquidDbContext db)
    {
        ConnectionString = db.Database.GetConnectionString();

        await db.Database.ExecuteSqlRawAsync((FrozenWorld.Sql() + FrozenWorld.SqlSinceTheLastRelease()).Replace("{", "{{").Replace("}", "}}")).ConfigureAwait(false);
        ProcessIds = await db.Set<DeploymentProcess>().Select(p => p.Id).ToHashSetAsync();
        StepProcesses = await db.Set<DeploymentStep>().ToDictionaryAsync(s => s.Id, s => s.ProcessId);
    }

    // The world's users have no password: they get that of a user made the ordinary way. A service account cannot sign in, so it becomes one afterwards.
    private async Task LetCallersSignInAsync()
    {
        var model = await CreateUserAsync($"frozen-{Guid.NewGuid():N}", Password).ConfigureAwait(false);

        await SqlAsync($"UPDATE user_account SET password_hash = (SELECT password_hash FROM user_account WHERE id = {model.UserAccount.Id}), is_service = false WHERE id >= {FrozenWorld.FirstCaller} AND id < {FrozenWorld.FirstCaller + FrozenCallers.All.Count}").ConfigureAwait(false);

        foreach (var caller in FrozenCallers.All.Where(caller => !caller.IsInternal && !caller.IsUnidentified)) await TokenOfAsync(caller).ConfigureAwait(false);

        foreach (var caller in FrozenCallers.All.Where(caller => caller.IsService)) await SqlAsync($"UPDATE user_account SET is_service = true WHERE id = {FrozenWorld.UserIdOf(caller)}").ConfigureAwait(false);
    }

    private async Task AddDisabledOwnerAsync()
    {
        var owner = await CreateUserAsync($"disabled-{Guid.NewGuid():N}", Password).ConfigureAwait(false);

        KeyOfDisabledOwner = $"key-of-disabled-owner-{Guid.NewGuid():N}";
        SignInOfDisabledOwner = (await LoginAsync(owner.UserAccount.UserName, Password).ConfigureAwait(false)).AccessToken;

        await AddApiKeyAsync(owner.UserAccount.Id, KeyOfDisabledOwner).ConfigureAwait(false);
        await SqlAsync($"UPDATE user_account SET is_disabled = true WHERE id = {owner.UserAccount.Id}").ConfigureAwait(false);
    }

    private Task SqlAsync(string sql) => Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(sql));

    private async Task<string> TokenOfAsync(FrozenCaller caller)
    {
        if (_tokens.TryGetValue(caller.Name, out var token)) return token;

        return _tokens[caller.Name] = (await LoginAsync($"caller{FrozenWorld.UserIdOf(caller)}", Password).ConfigureAwait(false)).AccessToken;
    }
}

public sealed class HaltSwitch
{
    public bool IsOn { get; set; }
}

/// <summary>Production's dry run stops the messages that were marked for it; this one stops every message while the switch is on.</summary>
public sealed class HaltingDryRunScope(HaltSwitch halt) : IDryRunScope
{
    private readonly DryRunScope _marked = new();

    public void Mark(object message) => _marked.Mark(message);

    public void Unmark(object message) => _marked.Unmark(message);

    public bool IsMarked(object message) => halt.IsOn || _marked.IsMarked(message);
}
