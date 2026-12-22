using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mediator.Net;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Enums;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// One project of <see cref="FrozenWorld"/> made private, then every message sent and every read made by every caller it is hidden from:
/// nothing about it is allowed, nothing tells it from a project that does not exist, and no answer mentions it. All of it again once the
/// project is deleted, which leaves its releases, deployments, tasks and events stored.
/// </summary>
public class PrivateProjectEverywhereTests : FrozenWorldTestBase<PrivateProjectEverywhereTests>
{
    private const string About = "Billing in Production";
    private const string Missing = "ids that do not exist";

    private static readonly string[] SeeIt = ["Space Owner on the space", "Space Owner on every space", "System Administrator on every space", "Owner of both spaces", "Through the space's owners team", "Squid itself"];

    // Everything of the project has "billing" in its name (the package of that name belongs to the space); its own numbers are used by nothing else of the world.
    private static readonly Regex Mention = new("billing(?!-web)|(?<![0-9.])(102|402|422|502|512|522|602|702|803|804|903|904|1003|1004|1103|1104)(?![0-9.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The server's own certificate is new in every run, and its digits can be anything.
    private static readonly Regex Thumbprint = new("\"[0-9A-F]{40}\"", RegexOptions.Compiled);

    public PrivateProjectEverywhereTests() : base("PrivateProjectEverywhere", "squid_it_private_project_everywhere")
    {
    }

    protected override Task PutWorldIntoDatabaseAsync() => RunSqlAsync(FrozenWorld.Sql() + FrozenWorld.AccessSql(FrozenWorld.Billing, ProjectAccess.Private));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NothingAboutIt_IsAllowed_NorAnsweredUnlikeWhatDoesNotExist(bool deleted)
    {
        await SeedAsync();

        if (deleted) await DeleteProjectAsync(FrozenWorld.Billing);

        var messages = FrozenMessages.All().Where(message => FrozenMessages.NamesSomethingOfAProject(message.Type)).ToList();
        var wrong = new ConcurrentBag<string>();

        await Parallel.ForEachAsync(CallersItIsHiddenFrom(FrozenCallers.All), new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) =>
        {
            var decisions = await DecideAllAsync(caller, messages, ct);

            for (var i = 0; i < messages.Count; i++) if (IsAboutIt(messages[i]) && decisions[i] == 'Y') wrong.Add($"{caller.Name} may send {messages[i].Name}");

            foreach (var type in messages.GroupBy(message => message.Type))
            {
                var (hidden, missing) = (DecisionOn(type.Key, About), DecisionOn(type.Key, Missing));

                if (hidden == 'p' && missing != 'p') wrong.Add($"{caller.Name} can tell {type.Key.Name} about it ({hidden}) from one about nothing ({missing})");
            }

            char DecisionOn(Type type, string @case) => decisions[messages.FindIndex(message => message.Type == type && message.Case == @case)];
        });

        string.Join("\n", wrong.Order(StringComparer.Ordinal)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoAnswer_MentionsIt(bool deleted)
    {
        await SeedAsync();

        if (deleted) await DeleteProjectAsync(FrozenWorld.Billing);

        var reads = FrozenReads.All().Where(read => !read.Case.Contains("Billing", StringComparison.Ordinal)).ToList();
        var mentions = new ConcurrentBag<string>();

        await Parallel.ForEachAsync(CallersItIsHiddenFrom(FrozenCallers.Readers), new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) =>
        {
            foreach (var read in reads)
            {
                await using var scope = ScopeOf(caller);

                var answer = Thumbprint.Replace(await FrozenReads.ReadInFullAsync(scope.Resolve<IMediator>(), read, ct), "\"\"");

                if (Mention.Match(answer) is { Success: true } found) mentions.Add($"{read.Name} tells {caller.Name}: ...{answer[Math.Max(0, found.Index - 60)..Math.Min(answer.Length, found.Index + 30)]}");
            }
        });

        string.Join("\n", mentions.Order(StringComparer.Ordinal)).ShouldBeEmpty();
    }

    // "Shop in Test and Billing in Production" fills in lists alone, which may hold no kind of thing that sits in a project.
    private static bool IsAboutIt(FrozenMessage message) => message.Case.Contains("Billing", StringComparison.Ordinal) && (!message.Case.Contains(" and ", StringComparison.Ordinal) || FrozenMessages.ListsSomethingOfAProject(message.Type));

    private static List<FrozenCaller> CallersItIsHiddenFrom(IReadOnlyList<FrozenCaller> callers)
    {
        SeeIt.ShouldBeSubsetOf(FrozenCallers.All.Select(caller => caller.Name));

        return callers.Where(caller => !SeeIt.Contains(caller.Name)).ToList();
    }
}
