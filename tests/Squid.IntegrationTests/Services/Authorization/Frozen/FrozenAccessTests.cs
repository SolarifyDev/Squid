using System.Collections.Concurrent;
using DbUp;
using DbUp.ScriptProviders;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Identity;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary>
/// What every kind of caller may do and see, frozen: every message, sent by every caller of <see cref="FrozenCallers"/> about every place of
/// <see cref="FrozenWorld"/>, decided by the real authorization step on real Postgres.
/// </summary>
public class FrozenAccessTests : FrozenAccessTestBase<FrozenAccessTests>
{
    public FrozenAccessTests() : base("FrozenAccess", "squid_it_frozen_access")
    {
    }

    protected override Task PutWorldIntoDatabaseAsync() => RunSqlAsync(FrozenWorld.Sql());
}

/// <summary>The same on an installation of the last released version that is then upgraded: people keep exactly what they had.</summary>
public class FrozenAccessAfterUpgradeTests : FrozenAccessTestBase<FrozenAccessAfterUpgradeTests>
{
    private const string LastReleasedScript = "20261223_add_assistant_local_runs.sql";

    public FrozenAccessAfterUpgradeTests() : base("FrozenAccessAfterUpgrade", "squid_it_frozen_access_upgrade")
    {
    }

    protected override async Task PutWorldIntoDatabaseAsync()
    {
        await RunSqlAsync("DROP SCHEMA public CASCADE; CREATE SCHEMA public;");

        RunScriptsUpTo(LastReleasedScript);

        await RunSqlAsync(FrozenWorld.BuiltInRoleNamesSql() + FrozenWorld.Sql());

        new DbUpRunner(ConnectionString).Run();
    }

    private void RunScriptsUpTo(string last)
    {
        var folder = Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder);
        var options = new FileSystemScriptOptions { IncludeSubDirectories = true, Filter = path => string.CompareOrdinal(Path.GetFileName(path), last) <= 0 };
        var result = DeployChanges.To.PostgresqlDatabase(ConnectionString).WithScriptsFromFileSystem(folder, options).WithTransaction().LogToNowhere().Build().PerformUpgrade();

        result.Successful.ShouldBeTrue(result.Error?.ToString());
        result.Scripts.ShouldContain(script => script.Name.EndsWith(last, StringComparison.Ordinal), "The scripts of the last release must end with the one named here");
    }
}

public abstract class FrozenAccessTestBase<TClass> : IntegrationTestBase<TClass>
{
    private const int Workers = 6;

    // Needs a permission that is only held inside a space, and says no space.
    private static readonly string[] RefusedToEverybody = ["GetTentacleDownloadsRequest"];

    protected FrozenAccessTestBase(string topic, string databaseName) : base(topic, databaseName, AccountServiceFakes.Register)
    {
    }

    protected abstract Task PutWorldIntoDatabaseAsync();

    [Fact]
    public async Task EveryMessage_IsAllowedAndRefusedAsBefore()
    {
        await SeedAsync();

        var messages = FrozenMessages.All().ToList();
        var columns = new ConcurrentDictionary<string, string>();

        await Parallel.ForEachAsync(FrozenCallers.All, new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) => columns[caller.Name] = await DecideAllAsync(caller, messages, ct));

        ShouldAllowSomebodyToSendEach(messages, columns);

        FrozenFile.ShouldMatch("decisions.txt", typeof(TClass).Name, Table(messages, columns), Explain);
    }

    [Fact]
    public async Task EveryRead_ShowsWhatItShowedBefore()
    {
        await SeedAsync();

        var reads = FrozenReads.All().ToList();
        var seen = new ConcurrentDictionary<string, string[]>();

        await Parallel.ForEachAsync(FrozenCallers.Readers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) => seen[caller.Name] = await ReadAllAsync(caller, reads, ct));

        FrozenFile.ShouldMatch("reads.txt", typeof(TClass).Name, FrozenReads.Lines(reads, seen), (before, now) => $"{before} -> {now}");
    }

    // A message refused to everybody who can sign in is more likely one this test does not fill in the way a client does.
    private static void ShouldAllowSomebodyToSendEach(List<FrozenMessage> messages, ConcurrentDictionary<string, string> columns)
    {
        var people = FrozenCallers.All.Where(caller => !caller.IsInternal && !caller.IsUnidentified).Select(caller => columns[caller.Name]).ToList();
        var refusedToAll = messages.Select((message, row) => (message.Type.Name, IsAllowed: people.Any(column => column[row] == 'Y'))).GroupBy(x => x.Name).Where(cases => !cases.Any(x => x.IsAllowed)).Select(cases => cases.Key);

        refusedToAll.ShouldBe(RefusedToEverybody, "no caller of the world may send these in any case: look at how the message is filled in");
    }

    private async Task<string[]> ReadAllAsync(FrozenCaller caller, List<FrozenMessage> reads, CancellationToken ct)
    {
        var seen = new string[reads.Count];

        for (var i = 0; i < reads.Count; i++)
        {
            await using var scope = ScopeOf(caller);

            seen[i] = await FrozenReads.ReadAsync(scope.Resolve<IMediator>(), reads[i], ct);
        }

        return seen;
    }

    private ILifetimeScope ScopeOf(FrozenCaller caller) => CurrentScope.BeginLifetimeScope(builder => builder.RegisterInstance(UserOf(caller)).As<ICurrentUser>().SingleInstance());

    // ── Deciding ────────────────────────────────────────────────────────────────────────────────

    private async Task<string> DecideAllAsync(FrozenCaller caller, List<FrozenMessage> messages, CancellationToken ct)
    {
        await using var scope = ScopeOf(caller);

        var step = new AuthorizationSpecification<IContext<IMessage>>(scope.Resolve<IAuthorizationService>(), scope.Resolve<ICurrentUser>(), scope.Resolve<IMessageScopeTargetResolver>(), scope.Resolve<IResourceScopeContext>());
        var decisions = new char[messages.Count];

        for (var i = 0; i < messages.Count; i++) decisions[i] = await DecideAsync(step, messages[i], ct);

        return new string(decisions);
    }

    private static async Task<char> DecideAsync(AuthorizationSpecification<IContext<IMessage>> step, FrozenMessage message, CancellationToken ct)
    {
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns((IMessage)message.Create());

        try
        {
            await step.BeforeExecute(context.Object, ct);
            await step.AfterExecute(context.Object, ct);

            return 'Y';
        }
        catch (Exception ex)
        {
            return LetterOf(ex, message);
        }
    }

    private static char LetterOf(Exception ex, FrozenMessage message) => ex switch
    {
        SystemResourceChangeDeniedException => 'S',
        PermissionDeniedException => '-',
        ResourcesInSeveralSpacesException => 'm',
        ResourceInUngrantedSpaceException => 'x',
        _ => throw new InvalidOperationException($"{message.Name} failed instead of being allowed or refused", ex)
    };

    private static ICurrentUser UserOf(FrozenCaller caller) => caller.IsInternal ? new InternalUser() : new Caller(caller.IsUnidentified ? null : FrozenWorld.UserIdOf(caller));

    private sealed record Caller(int? Id) : ICurrentUser
    {
        public string Name => $"caller{Id}";
        public bool IsInternal => false;
    }

    // ── The file ────────────────────────────────────────────────────────────────────────────────

    private static List<string> Table(List<FrozenMessage> messages, ConcurrentDictionary<string, string> columns)
    {
        var callers = FrozenCallers.All;
        var width = messages.Max(message => message.Name.Length);

        List<string> lines =
        [
            "Y allowed   - refused: permission   x refused as if missing: another space   m refused as if missing: several spaces   S refused: shared by every space",
            .. callers.Select((caller, i) => $"column {i + 1} : {caller.Name}"),
            .. messages.Select((message, row) => $"{message.Name.PadRight(width)} : {string.Concat(callers.Select((caller, i) => (i > 0 && i % 8 == 0 ? " " : "") + columns[caller.Name][row]))}")
        ];

        return lines;
    }

    private static string Explain(string before, string now)
    {
        var (was, nowIs) = (Letters(before), Letters(now));

        if (before.StartsWith("column ", StringComparison.Ordinal) || was.Length != nowIs.Length) return $"{before} -> {now}";

        return string.Join("; ", FrozenCallers.All.Where((_, i) => was[i] != nowIs[i]).Select(caller => $"{caller.Name}: {was[FrozenCallers.All.ToList().IndexOf(caller)]} -> {nowIs[FrozenCallers.All.ToList().IndexOf(caller)]}"));
    }

    private static string Letters(string line) => line[(line.IndexOf(" : ", StringComparison.Ordinal) + 3)..].Replace(" ", "");

    // ── The world ───────────────────────────────────────────────────────────────────────────────

    private async Task SeedAsync()
    {
        await SeedBuiltInRolesAsync();
        await PutWorldIntoDatabaseAsync();
        await SeedBuiltInRolesAsync();
    }

    // What every start of the server does.
    private Task SeedBuiltInRolesAsync() => Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));

    protected string ConnectionString => CurrentScope.Resolve<SquidDbContext>().Database.GetConnectionString();

    protected Task RunSqlAsync(string sql) => Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(sql.Replace("{", "{{").Replace("}", "}}")));
}
