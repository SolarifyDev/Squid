using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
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
    private GitRepositoryTriggerHandler Handler => new(_client.Object, _packages.Object);

    [Fact]
    public async Task DetailValidationDoesNotReadTheConfiguredAccount()
    {
        var repository = Repository();
        var definition = Definition(repository);

        (await Handler.ValidateAsync(definition, default)).ChannelId.ShouldBe(23);
        _client.VerifyNoOtherCalls();
        _client.Setup(x => x.ValidateAsync(new(repository.Url, repository.Branch, repository.AccountId, 7), default))
            .Returns(Task.CompletedTask);
        await Handler.ValidateForWriteAsync(definition, default);
        _client.VerifyAll();
    }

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
    public async Task ChangedHeadPreparesReleaseWithConfiguredChannelAndCommitEvidence()
    {
        var definition = Definition(Repository());
        var cursor = await Baseline(definition);
        Read("https://example.com/app.git", First, Second, "src/app.cs");
        TriggerActionPlan prepared = null;
        using var cancellation = new CancellationTokenSource();
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), cancellation.Token))
            .Callback<ProjectTriggerDefinition, TriggerActionPlan, CancellationToken>((_, plan, _) =>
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
        _client.Verify(x => x.ReadAsync(It.Is<GitRepositoryReadRequest>(r => r.SpaceId == 7 && r.AccountId == 19 && r.Branch == "main"), First, cancellation.Token), Times.Once);
    }

    [Fact]
    public async Task RepeatedHeadDoesNotPrepareAnotherRelease()
    {
        var definition = Definition(Repository());
        var cursor = await Baseline(definition);
        Read("https://example.com/app.git", First, First, "src/app.cs");

        var result = await Observe(definition, cursor);

        result.Occurrences.ShouldBeEmpty();
        result.NextCursor.ShouldBe(cursor);
        _packages.VerifyNoOtherCalls();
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
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), default)).Returns(Task.CompletedTask);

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
        _client.Setup(x => x.ReadAsync(It.IsAny<GitRepositoryReadRequest>(), First, default))
            .ReturnsAsync(new GitRepositorySnapshot(Second, [], BaselineReset: true));

        var reset = await Observe(definition, cursor);

        reset.Occurrences.ShouldHaveSingleItem().SkipReason.ShouldContain("baseline was reset");
        _packages.VerifyNoOtherCalls();
        var third = new string('3', 40);
        Read(repository.Url, Second, third, "src/app.cs");
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), default)).Returns(Task.CompletedTask);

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

    [Theory]
    [InlineData("docs/readme.md")]
    [InlineData("src/generated/client.cs")]
    public async Task NonMatchingOrExcludedPathsSkipReleaseAndAdvanceHead(string path)
    {
        var repository = Repository();
        repository.IncludePaths = ["src/**"];
        repository.ExcludePaths = ["src/generated/**"];
        var definition = Definition(repository);
        var cursor = await Baseline(definition);
        Read(repository.Url, First, Second, path);

        var result = await Observe(definition, cursor);

        var occurrence = result.Occurrences.ShouldHaveSingleItem();
        occurrence.Action.ShouldBeNull();
        occurrence.SkipReason.ShouldBe("No changed file matched the path filters.");
        JsonSerializer.Deserialize<Dictionary<string, string>>(result.NextCursor).Values.ShouldContain(Second);
        _packages.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RepositoriesMaintainIndependentHeadsAndOccurrences()
    {
        var definition = Definition(Repository(), Repository("https://example.com/other.git"));
        var cursor = await Baseline(definition);
        Read("https://example.com/app.git", First, Second, "src/app.cs");
        Read("https://example.com/other.git", First, First);
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var firstChange = await Observe(definition, cursor);
        var firstOccurrence = firstChange.Occurrences.ShouldHaveSingleItem();
        Read("https://example.com/app.git", Second, Second);
        Read("https://example.com/other.git", First, Second, "src/other.cs");

        var otherChange = await Observe(definition, firstChange.NextCursor);
        var otherOccurrence = otherChange.Occurrences.ShouldHaveSingleItem();
        otherOccurrence.OccurrenceKey.ShouldNotBe(firstOccurrence.OccurrenceKey);
        JsonSerializer.Deserialize<Dictionary<string, string>>(otherChange.NextCursor).Values.ShouldAllBe(x => x == Second);
        _packages.Verify(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        _client.VerifyAll();
    }

    [Theory]
    [InlineData("src/*.cs", "src/app.cs", true)]
    [InlineData("src/*.cs", "src/nested/app.cs", false)]
    [InlineData("src/**/*.cs", "src/app.cs", true)]
    [InlineData("src/**/*.cs", "src/nested/app.cs", true)]
    [InlineData("src/**", "src/a/b/file.txt", true)]
    [InlineData("src/file?.cs", "src/file1.cs", true)]
    [InlineData("src/file?.cs", "src/file12.cs", false)]
    [InlineData("src/file?.cs", "src/file/.cs", false)]
    [InlineData("src/[a-c]pp.cs", "src/app.cs", true)]
    [InlineData("src/[a-c]pp.cs", "src/zpp.cs", false)]
    [InlineData("src/[ab]pp.cs", "src/bpp.cs", true)]
    [InlineData("src/app.cs", "other/src/app.cs", false)]
    public async Task PathGlobsMatchGitPaths(string pattern, string path, bool matches)
    {
        var repository = Repository();
        repository.IncludePaths = [pattern];
        var definition = Definition(repository);
        var cursor = await Baseline(definition);
        Read(repository.Url, First, Second, path);
        if (matches)
            _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        var occurrence = (await Observe(definition, cursor)).Occurrences.ShouldHaveSingleItem();

        (occurrence.Action != null).ShouldBe(matches);
        (occurrence.SkipReason != null).ShouldBe(!matches);
        _packages.Verify(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>()), matches ? Times.Once() : Times.Never());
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
        _packages.Setup(x => x.PrepareAsync(definition, It.IsAny<TriggerActionPlan>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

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
            .ReturnsAsync(new GitRepositorySnapshot(commit, paths));

    private static GitRepositoryTriggerRepository Repository(string url = "https://example.com/app.git") => new()
        { Url = url, Branch = "main", AccountId = 19 };

    private static ProjectTriggerDefinition Definition(params GitRepositoryTriggerRepository[] repositories) => new(
        17, 7, ProjectTriggerTypes.GitRepository, ProjectTriggerActions.CreateRelease,
        JsonSerializer.Serialize(new { schemaVersion = 1, channelId = 23, repositories }));
}
