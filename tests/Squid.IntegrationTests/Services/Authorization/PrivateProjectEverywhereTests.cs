using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mediator.Net;
using Squid.Core.Services.Authorization.Scopes;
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
    private static readonly string[] SeeIt = ["Space Owner on the space", "Space Owner on every space", "System Administrator on every space", "Owner of both spaces", "Through the space's owners team", "Squid itself"];

    /// <summary>
    /// Told apart, and kept: what these may do in the other space alone is asked of something in Main while naming the other space. "It belongs to another space" is what they are told about every
    /// project of Main, private or not, so it says nothing about this one.
    /// </summary>
    private static readonly string[] ActOnlyInTheOtherSpace = ["Owner of the other space", "Viewer of Shop, owner of the other space"];

    // Everything of the project has "billing" in its name (the package of that name belongs to the space); its own numbers are used by nothing else of the world.
    private static readonly Regex Mention = new("billing(?!-web)|(?<![0-9.])(102|402|422|502|512|522|602|702|803|804|903|904|1003|1004|1103|1104|2402|2412|2422|2432|2442|2453|2454|2463|2464)(?![0-9.])", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // The server's own certificate is new in every run and its version ends with the commit it was built from: the digits of both can be anything.
    private static readonly Regex AnyDigits = new("\"[0-9A-F]{40}\"|\\\\u002B[0-9a-f]{40}\"", RegexOptions.Compiled);

    public PrivateProjectEverywhereTests() : base("PrivateProjectEverywhere", "squid_it_private_project_everywhere")
    {
    }

    protected override Task PutWorldIntoDatabaseAsync() => RunSqlAsync(FrozenWorld.Sql() + FrozenWorld.SqlSinceTheLastRelease() + FrozenWorld.AccessSql(FrozenWorld.Billing, ProjectAccess.Private));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NothingAboutIt_IsAllowed(bool deleted)
    {
        await SeedAsync();

        if (deleted) await DeleteProjectAsync(FrozenWorld.Billing);

        var messages = FrozenMessages.All().Where(message => FrozenMessages.NamesSomethingOfAProject(message.Type)).ToList();
        var wrong = new ConcurrentBag<string>();

        await Parallel.ForEachAsync(CallersItIsHiddenFrom(FrozenCallers.All), new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) =>
        {
            var decisions = await DecideAllAsync(caller, messages, ct);

            for (var i = 0; i < messages.Count; i++) if (IsAboutIt(messages[i]) && decisions[i] == 'Y') wrong.Add($"{caller.Name} may send {messages[i].Name}");
        });

        string.Join("\n", wrong.Order(StringComparer.Ordinal)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EveryMessageAboutIt_IsAnsweredAsAboutWhatDoesNotExist(bool deleted)
    {
        await SeedAsync();

        if (deleted) await DeleteProjectAsync(FrozenWorld.Billing);

        var pairs = FrozenMessages.Types.Where(FrozenMessages.NamesSomethingOfAProject).SelectMany(FrozenMessages.OfBillingAndOfNothing).ToList();
        var toldApart = new ConcurrentBag<string>();

        await Parallel.ForEachAsync(CallersItIsHiddenFrom(FrozenCallers.All), new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) =>
        {
            var ofBilling = await DecideAllAsync(caller, pairs.Select(pair => pair.OfBilling).ToList(), ct);
            var ofNothing = await DecideAllAsync(caller, pairs.Select(pair => pair.OfNothing).ToList(), ct);

            for (var i = 0; i < pairs.Count; i++) if (ofBilling[i] != ofNothing[i] && !BelongsToAnotherSpace(caller, pairs[i].OfBilling, ofBilling[i])) toldApart.Add($"{caller.Name} | {pairs[i].OfBilling.Name}: {ofBilling[i]} about it, {ofNothing[i]} about nothing");
        });

        string.Join("\n", toldApart.Order(StringComparer.Ordinal)).ShouldBeEmpty();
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

                var answer = AnyDigits.Replace(await FrozenReads.ReadInFullAsync(scope.Resolve<IMediator>(), read, ct), "\"\"");

                if (Mention.Match(answer) is { Success: true } found) mentions.Add($"{read.Name} tells {caller.Name}: ...{answer[Math.Max(0, found.Index - 60)..Math.Min(answer.Length, found.Index + 30)]}");
            }
        });

        string.Join("\n", mentions.Order(StringComparer.Ordinal)).ShouldBeEmpty();
    }

    private static bool BelongsToAnotherSpace(FrozenCaller caller, FrozenMessage message, char answer) => answer == 'x' && message.Case.EndsWith("in Other", StringComparison.Ordinal) && ActOnlyInTheOtherSpace.Contains(caller.Name);

    // A kind that does not say so would tell a hidden project from a missing one, and would not be sent by the tests above.
    [Fact]
    public async Task KindsInsideAProject_AreExactlyThoseWhoseResolverFindsOne()
    {
        await SeedAsync();

        await Run<IResourceScopeResolverRegistry>(async registry =>
        {
            foreach (var kind in Enum.GetValues<ResourceKind>())
            {
                var located = await registry.Get(kind).LocateAsync([FrozenWorld.ShopInTest.IdOf(kind)], CancellationToken.None);

                registry.Get(kind).IsInsideAProject.ShouldBe(located.ShouldHaveSingleItem(kind.ToString()).Targets.Any(target => target.ProjectId != null), kind.ToString());
            }
        });
    }

    // "Shop in Test and Billing in Production" fills in lists alone, which may hold no kind of thing that sits in a project.
    private static bool IsAboutIt(FrozenMessage message) => message.Case.Contains("Billing", StringComparison.Ordinal) && (!message.Case.Contains(" and ", StringComparison.Ordinal) || FrozenMessages.ListsSomethingOfAProject(message.Type));

    private static List<FrozenCaller> CallersItIsHiddenFrom(IReadOnlyList<FrozenCaller> callers)
    {
        SeeIt.ShouldBeSubsetOf(FrozenCallers.All.Select(caller => caller.Name));

        return callers.Where(caller => !SeeIt.Contains(caller.Name)).ToList();
    }
}
