using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.UnitTests.Services.ProjectTriggers;

public class GitRepositoryTriggerHandlerTests
{
    private const string First = "1111111111111111111111111111111111111111";
    private const string Second = "2222222222222222222222222222222222222222";
    private static readonly DateTimeOffset Now = new(2026, 12, 2, 9, 0, 0, TimeSpan.Zero);
    private readonly Mock<IGitRepositoryClient> _client = new(MockBehavior.Strict);
    private readonly Mock<ITriggerReleasePackageResolver> _packages = new(MockBehavior.Strict);
    private GitRepositoryTriggerHandler Handler => new(_client.Object, _packages.Object, new(), new FakeTimeProvider(Now));

    [Fact]
    public async Task FirstPollRecordsBaselineWithoutPreparingRelease()
    {
        var definition = Definition(Repository());
        Read("https://example.com/app.git", null, First);

        var observation = await Handler.PollAsync(definition, null, Now, default);
        var result = await Handler.EvaluateAsync(definition, observation, null, default);

        observation.SourceKey.ShouldBe("git-repositories");
        result.Occurrences.ShouldBeEmpty();
        JsonSerializer.Deserialize<Dictionary<string, string>>(result.NextCursor).Values.ShouldBe(new[] { First });
        result.NextDueAt.ShouldBe(Now.AddMinutes(3));
        _client.VerifyAll();
        _packages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SameCommitWithDifferentHexCasingDoesNotCreateAnOccurrence()
    {
        var repository = Repository();
        var definition = Definition(repository);
        var previous = new string('A', 40);
        var head = new string('a', 40);
        var cursor = JsonSerializer.Serialize(new Dictionary<string, string> { [GitRepositoryTriggerHandler.Identity(repository)] = previous });
        Read(repository.Url, previous, head);

        var result = await Observe(definition, cursor);

        result.Occurrences.ShouldBeEmpty();
        result.Summary.ShouldBe("No new Git commits.");
        JsonSerializer.Deserialize<Dictionary<string, string>>(result.NextCursor).Values.ShouldBe(new[] { head });
        _packages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ChangedHeadPreparesReleaseWithConfiguredChannelAndCommitEvidence()
    {
        var definition = Definition(Repository());
        var cursor = await Baseline(definition);
        Read("https://example.com/app.git", First, Second, "src/app.cs");
        TriggerActionPlan prepared = null;
        using var cancellation = new CancellationTokenSource();
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), cancellation.Token, null))
            .Callback<ProjectTriggerDefinition, TriggerActionPlan, CancellationToken, IReadOnlyDictionary<(int, string), FeedVersionListing>>((_, plan, _, _) =>
            {
                plan.ChannelId.ShouldBe(23);
                prepared = plan;
            }).Returns(Task.CompletedTask);

        var result = await Observe(definition, cursor, cancellation.Token);

        var occurrence = result.Occurrences.ShouldHaveSingleItem();
        occurrence.Action.ShouldBeSameAs(prepared);
        occurrence.SkipReason.ShouldBeNull();
        occurrence.OccurrenceKey.ShouldEndWith(Second);
        using var evidence = JsonDocument.Parse(occurrence.EvidenceJson);
        evidence.RootElement.GetProperty("commit").GetString().ShouldBe(Second);
        evidence.RootElement.GetProperty("previousCommit").GetString().ShouldBe(First);
        evidence.RootElement.GetProperty("branch").GetString().ShouldBe("main");
        _packages.VerifyAll();
        _client.Verify(x => x.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.SpaceId == 7 && r.AccountId == 19 && r.Branch == "main"), First, It.Is<CancellationToken>(ct => ct.CanBeCanceled)), Times.Once);
    }

    [Fact]
    public async Task TrailingSlashUsesNormalizedUrlAndPreservesTheExistingCursorAndRunKeys()
    {
        var repository = Repository("https://example.com/app.git/");
        var normalized = Repository();
        var definition = Definition(repository);
        var legacyIdentity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repository.Url + "\n" + repository.Branch))).ToLowerInvariant();
        var identity = GitRepositoryTriggerHandler.Identity(normalized);
        var cursor = JsonSerializer.Serialize(new Dictionary<string, string> { [legacyIdentity] = First });
        Read(normalized.Url, First, Second, "src/app.cs");
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), default, null)).Returns(Task.CompletedTask);

        var result = await Observe(definition, cursor);

        var occurrence = result.Occurrences.ShouldHaveSingleItem();
        occurrence.OccurrenceKey.ShouldBe($"git:{legacyIdentity}:{Second}");
        using var evidence = JsonDocument.Parse(occurrence.EvidenceJson);
        evidence.RootElement.GetProperty("repository").GetString().ShouldBe(identity);
        evidence.RootElement.GetProperty("repositoryUrl").GetString().ShouldBe(normalized.Url);
        JsonSerializer.Deserialize<Dictionary<string, string>>(result.NextCursor)
            .ShouldBe(new Dictionary<string, string> { [identity] = Second });

        _client.Setup(x => x.ValidateAsync(new(normalized.Url, repository.Branch, repository.AccountId, 7), default))
            .Returns(Task.CompletedTask);
        var queued = new ProjectTriggerRun { EvidenceJson = JsonSerializer.Serialize(new { repository = legacyIdentity }) };
        (await Handler.PrepareExecutionAsync(definition, queued, occurrence.Action, default)).Reason.ShouldBeNull();
        _client.VerifyAll();
    }

    [Fact]
    public async Task MissingHistoryResetsTheBaselineAndTheNextMatchingCommitCreatesAnOccurrence()
    {
        var repository = Repository();
        var definition = Definition(repository);
        var cursor = await Baseline(definition);
        _client.Setup(x => x.ReadAsync(It.IsAny<GitRepositoryReadRequest>(), First, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GitRepositorySnapshot(Second, false, BaselineReset: true));

        var reset = await Observe(definition, cursor);

        reset.Occurrences.ShouldHaveSingleItem().SkipReason.ShouldContain("baseline was reset");
        _packages.VerifyNoOtherCalls();
        var third = new string('3', 40);
        Read(repository.Url, Second, third, "src/app.cs");
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), default, null)).Returns(Task.CompletedTask);

        (await Observe(definition, reset.NextCursor)).Occurrences.ShouldHaveSingleItem().Action.ShouldNotBeNull();
    }

    [Fact]
    public async Task ChangedHeadWithoutChangedPathsSkipsReleaseAndAdvancesHead()
    {
        var definition = Definition(Repository());
        var cursor = await Baseline(definition);
        Read("https://example.com/app.git", First, Second);

        var result = await Observe(definition, cursor);

        var occurrence = result.Occurrences.ShouldHaveSingleItem();
        occurrence.Action.ShouldBeNull();
        occurrence.SkipReason.ShouldNotBeNullOrWhiteSpace();
        JsonSerializer.Deserialize<Dictionary<string, string>>(result.NextCursor).Values.ShouldContain(Second);
        _packages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CancelDuringReadCancelsTheRemoteAndDiscardsPartialResults()
    {
        using var stop = new CancellationTokenSource();
        var definition = Definition(Repository(), Repository("https://example.com/slow.git"));
        Read("https://example.com/app.git", null, First);
        _client.Setup(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Url.EndsWith("/slow.git")), null, It.IsAny<CancellationToken>()))
            .Returns<GitRepositoryReadRequest, string, CancellationToken>((_, _, ct) =>
            {
                stop.Cancel();
                ct.IsCancellationRequested.ShouldBeTrue();
                return Task.FromCanceled<GitRepositorySnapshot>(ct);
            });

        await Should.ThrowAsync<OperationCanceledException>(() => Observe(definition, null, stop.Token));
        _packages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TimedOutReadLeavesHealthyBaselineAndSchedulesRetryFromCompletion()
    {
        var clock = new FakeTimeProvider(Now);
        var handler = new GitRepositoryTriggerHandler(_client.Object, _packages.Object, new() { CommandTimeoutSeconds = 90 }, clock);
        var definition = Definition(Repository(), Repository("https://example.com/slow.git"));
        Read("https://example.com/app.git", null, First);
        _client.Setup(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Url.EndsWith("/slow.git")), null, It.IsAny<CancellationToken>()))
            .Returns<GitRepositoryReadRequest, string, CancellationToken>((_, _, ct) =>
            {
                clock.Advance(TimeSpan.FromSeconds(90));
                return Task.FromCanceled<GitRepositorySnapshot>(ct);
            });
        var observation = await handler.PollAsync(definition, null, Now, default);
        var result = await handler.EvaluateAsync(definition, observation, null, default);

        result.Occurrences.ShouldBeEmpty();
        result.Summary.ShouldContain("took too long");
        result.NextDueAt.ShouldBe(clock.GetUtcNow().AddMinutes(1));
        JsonSerializer.Deserialize<Dictionary<string, string>>(result.NextCursor).Values.ShouldBe(new[] { First });
    }

    [Fact]
    public async Task FourStalledReadsLeaveTimeForTheFifthRepository()
    {
        var clock = new FakeTimeProvider(Now);
        var handler = new GitRepositoryTriggerHandler(_client.Object, _packages.Object, new() { CommandTimeoutSeconds = 90 }, clock);
        var slow = Enumerable.Range(1, 4).Select(i => Repository($"https://example.com/slow-{i}.git")).ToArray();
        var definition = Definition([.. slow, Repository()]);
        _client.Setup(c => c.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Url.Contains("/slow-")), null, It.IsAny<CancellationToken>()))
            .Returns<GitRepositoryReadRequest, string, CancellationToken>(async (_, _, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                throw new InvalidOperationException();
            });
        Read("https://example.com/app.git", null, First);
        var polling = handler.PollAsync(definition, null, Now, default);
        _client.Verify(c => c.ReadAsync(It.IsAny<GitRepositoryReadRequest>(), null, It.IsAny<CancellationToken>()), Times.Exactly(4));
        clock.Advance(TimeSpan.FromSeconds(45));
        var observation = await polling.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await handler.EvaluateAsync(definition, observation, null, default);

        result.Summary.ShouldContain("took too long");
        JsonSerializer.Deserialize<Dictionary<string, string>>(result.NextCursor).Values.ShouldBe(new[] { First });
    }

    [Fact]
    public async Task RepositoriesMaintainIndependentHeadsAndOccurrences()
    {
        var definition = Definition(Repository(), Repository("https://example.com/other.git"));
        var cursor = await Baseline(definition);
        Read("https://example.com/app.git", First, Second, "src/app.cs");
        Read("https://example.com/other.git", First, First);
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>(), null)).Returns(Task.CompletedTask);

        var firstChange = await Observe(definition, cursor);
        var firstOccurrence = firstChange.Occurrences.ShouldHaveSingleItem();
        Read("https://example.com/app.git", Second, Second);
        Read("https://example.com/other.git", First, Second, "src/other.cs");

        var otherChange = await Observe(definition, firstChange.NextCursor);
        var otherOccurrence = otherChange.Occurrences.ShouldHaveSingleItem();
        otherOccurrence.OccurrenceKey.ShouldNotBe(firstOccurrence.OccurrenceKey);
        JsonSerializer.Deserialize<Dictionary<string, string>>(otherChange.NextCursor).Values.ShouldAllBe(x => x == Second);
        _packages.Verify(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>(), null), Times.Exactly(2));
        _client.VerifyAll();
    }

    [Theory]
    [InlineData("src/*.cs", "src/app.cs", true)]
    [InlineData("src/*.cs", "src/nested/app.cs", false)]
    [InlineData("src/**/*.cs", "src/app.cs", true)]
    [InlineData("src/**/*.cs", "src/nested/app.cs", true)]
    [InlineData("src/file?.cs", "src/file1.cs", true)]
    [InlineData("src/file?.cs", "src/file12.cs", false)]
    [InlineData("src/file?.cs", "src/file/.cs", false)]
    [InlineData("src/[a-c]pp.cs", "src/app.cs", true)]
    [InlineData("src/[a-c]pp.cs", "src/zpp.cs", false)]
    [InlineData("src/app.cs", "other/src/app.cs", false)]
    public async Task PathGlobsMatchGitPaths(string pattern, string path, bool matches)
    {
        var repository = Repository();
        repository.IncludePaths = [pattern];
        var definition = Definition(repository);
        var cursor = await Baseline(definition);
        Read(repository.Url, First, Second, path);
        if (matches)
            _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>(), null)).Returns(Task.CompletedTask);

        var occurrence = (await Observe(definition, cursor)).Occurrences.ShouldHaveSingleItem();

        (occurrence.Action != null).ShouldBe(matches);
        (occurrence.SkipReason != null).ShouldBe(!matches);
        _packages.Verify(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>(), null), matches ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("src/old.cs", "docs/new.cs")]
    [InlineData("docs/old.cs", "src/new.cs")]
    public async Task RenameMatchesEitherOldOrNewPath(string oldPath, string newPath)
    {
        var repository = Repository();
        repository.IncludePaths = ["src/**"];
        var definition = Definition(repository);
        var cursor = await Baseline(definition);
        Read(repository.Url, First, Second, oldPath, newPath);
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>(), null)).Returns(Task.CompletedTask);

        var result = await Observe(definition, cursor);

        result.Occurrences.ShouldHaveSingleItem().Action.ShouldNotBeNull();
        _packages.VerifyAll();
    }

    private async Task<string> Baseline(ProjectTriggerDefinition definition)
    {
        using var configuration = JsonDocument.Parse(definition.ConfigurationJson);
        foreach (var repository in configuration.RootElement.GetProperty("repositories").EnumerateArray())
            Read(repository.GetProperty("Url").GetString(), null, First);
        return (await Observe(definition, null)).NextCursor;
    }

    private async Task<TriggerEvaluation> Observe(ProjectTriggerDefinition definition, string cursor, CancellationToken ct = default)
    {
        var observation = await Handler.PollAsync(definition, cursor, Now, ct);
        return await Handler.EvaluateAsync(definition, observation, cursor, ct);
    }

    private void Read(string url, string previous, string commit, params string[] paths) =>
        _client.Setup(x => x.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.Url == url), previous, It.IsAny<CancellationToken>()))
            .ReturnsAsync((GitRepositoryReadRequest request, string _, CancellationToken _) =>
                new GitRepositorySnapshot(commit, request.MatchPath == null ? paths.Length > 0 : paths.Any(request.MatchPath)));

    private static GitRepositoryTriggerRepository Repository(string url = "https://example.com/app.git") => new()
        { Url = url, Branch = "main", AccountId = 19 };

    private static ProjectTriggerDefinition Definition(params GitRepositoryTriggerRepository[] repositories) => new(
        17, 7, ProjectTriggerTypes.GitRepository, ProjectTriggerActions.CreateRelease,
        JsonSerializer.Serialize(new { schemaVersion = 1, channelId = 23, repositories }));
}
