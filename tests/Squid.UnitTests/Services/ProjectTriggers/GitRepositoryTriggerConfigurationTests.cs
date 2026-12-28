using System.Text.Json.Nodes;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.GitRepositories;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.UnitTests.Services.ProjectTriggers;

public class GitRepositoryTriggerConfigurationTests
{
    private const string Configuration = """{"schemaVersion":1,"channelId":23,"repositories":[{"url":"https://example.com/app.git","branch":"main","accountId":19}]}""";

    [Fact]
    public async Task ValidationReturnsChannelAndWriteValidationChecksEveryRepository()
    {
        var configuration = JsonNode.Parse(Configuration);
        configuration["repositories"].AsArray().Add(JsonNode.Parse("""{"url":"https://example.com/other.git","branch":"feature/release"}"""));
        var client = new Mock<IGitRepositoryClient>(MockBehavior.Strict);
        using var cancellation = new CancellationTokenSource();
        client.Setup(x => x.ValidateAsync(new GitRepositoryReadRequest("https://example.com/app.git", "main", 19, 7), cancellation.Token)).Returns(Task.CompletedTask);
        client.Setup(x => x.ValidateAsync(new GitRepositoryReadRequest("https://example.com/other.git", "feature/release", null, 7), cancellation.Token)).Returns(Task.CompletedTask);
        var handler = new GitRepositoryTriggerHandler(client.Object, Mock.Of<ITriggerReleasePackageResolver>(), new());

        var scope = await handler.ValidateAsync(Definition(configuration.ToJsonString()), cancellation.Token);

        scope.ChannelId.ShouldBe(23);
        client.VerifyNoOtherCalls();
        await handler.ValidateForWriteAsync(Definition(configuration.ToJsonString()), cancellation.Token);
        client.VerifyAll();
        client.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("http://example.com/app.git")]
    [InlineData("https://example.com/team@app.git")]
    [InlineData(null)]
    public Task InvalidRepositoryUrlIsRejectedBeforeClientValidation(string url) => RejectRepositoryField("url", url);

    [Theory]
    [InlineData(null)]
    [InlineData("-main")]
    [InlineData("refs/heads/main")]
    [InlineData("main.")]
    [InlineData("main..next")]
    [InlineData("main@{1}")]
    [InlineData("feature//main")]
    [InlineData("feature/.main")]
    [InlineData("feature/main.lock")]
    [InlineData("main\nnext")]
    [InlineData("main*")]
    public Task InvalidBranchIsRejectedBeforeClientValidation(string branch) => RejectRepositoryField("branch", branch);

    [Theory]
    [InlineData("includePaths")]
    [InlineData("excludePaths")]
    public Task NullPathCollectionsAreRejected(string field) => RejectRepositoryField(field, null);

    [Theory]
    [InlineData(" ")]
    [InlineData("/src/**")]
    [InlineData("src\\*.cs")]
    [InlineData("src/[abc")]
    [InlineData("src/[!a]")]
    [InlineData("src/[z-a]")]
    public async Task InvalidGlobIsRejected(string pattern)
    {
        var config = JsonNode.Parse(Configuration);
        config["repositories"][0]["includePaths"] = new JsonArray(pattern);
        await Reject(config.ToJsonString());
    }

    [Theory]
    [InlineData("{\"schemaVersion\":1,\"channelId\":23,\"repositories\":null}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":23,\"repositories\":[]}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":23,\"repositories\":[null]}")]
    public Task MissingRepositoryEntriesAreRejected(string json) => Reject(json);

    [Fact]
    public async Task NonPositiveChannelIsRejected()
    {
        var config = JsonNode.Parse(Configuration);
        config["channelId"] = 0;
        await Reject(config.ToJsonString());
    }

    [Fact]
    public async Task NonPositiveAccountIsRejected()
    {
        var config = JsonNode.Parse(Configuration);
        config["repositories"][0]["accountId"] = 0;
        await Reject(config.ToJsonString());
    }

    [Fact]
    public async Task DuplicateRepositoryIdentityIsRejectedEvenWithDifferentAccount()
    {
        var config = JsonNode.Parse(Configuration);
        var duplicate = config["repositories"][0].DeepClone();
        duplicate["accountId"] = 20;
        duplicate["url"] = "https://example.com/app.git/";
        config["repositories"].AsArray().Add(duplicate);
        await Reject(config.ToJsonString());
    }

    [Theory]
    [InlineData("includePaths")]
    [InlineData("excludePaths")]
    public async Task PathFilterCountsAreCappedPerList(string field)
    {
        var config = JsonNode.Parse(Configuration);
        var patterns = new JsonArray();
        for (var i = 0; i <= GitRepositoryTriggerConfiguration.MaxPathFilters; i++) patterns.Add($"src/{i}/**");
        config["repositories"][0][field] = patterns;

        await Reject(config.ToJsonString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownFieldsAreRejected(bool root)
    {
        var config = JsonNode.Parse(Configuration);
        (root ? config : config["repositories"][0])["unexpected"] = true;
        await Reject(config.ToJsonString());
    }

    [Fact]
    public async Task RepositoryAndStringSizeLimitsAreEnforced()
    {
        var config = JsonNode.Parse(Configuration);
        for (var i = 0; i < 10; i++)
            config["repositories"].AsArray().Add(JsonNode.Parse($$"""{"url":"https://example.com/app{{i}}.git","branch":"main"}"""));
        await Reject(config.ToJsonString());
        await RejectRepositoryField("url", "https://example.com/" + new string('a', 2048));
        await RejectRepositoryField("branch", new string('a', 256));
        config = JsonNode.Parse(Configuration);
        config["repositories"][0]["excludePaths"] = new JsonArray(new string('a', 513));
        await Reject(config.ToJsonString());
    }

    private static async Task RejectRepositoryField(string field, string value)
    {
        var config = JsonNode.Parse(Configuration);
        config["repositories"][0][field] = value;
        await Reject(config.ToJsonString());
    }

    private static async Task Reject(string json)
    {
        var client = new Mock<IGitRepositoryClient>(MockBehavior.Strict);
        var handler = new GitRepositoryTriggerHandler(client.Object, Mock.Of<ITriggerReleasePackageResolver>(), new());
        await Should.ThrowAsync<ArgumentException>(() => handler.ValidateForWriteAsync(Definition(json), default));
        client.VerifyNoOtherCalls();
    }

    private static ProjectTriggerDefinition Definition(string json) => new(
        17, 7, ProjectTriggerTypes.GitRepository, ProjectTriggerActions.CreateRelease, json);
}
