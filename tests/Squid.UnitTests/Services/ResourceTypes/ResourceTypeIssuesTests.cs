using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentValidation;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.ResourceTypes;
using Squid.Core.Validators.Deployments;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Enums;

namespace Squid.UnitTests.Services.ResourceTypes;

public class ResourceTypeIssuesTests
{
    // ── Accounts ────────────────────────────────────────────────────────────

    [Fact]
    public void AValidAccountCreate_HasNoIssue_FieldNamesIgnoringCase()
    {
        Issues(Account(AccountType.AmazonWebServicesAccount, """{"AccessKey":"AKIA","secretKey":"s"}""")).ShouldBeEmpty();
    }

    [Fact]
    public void AnUnknownCredentialField_IsAnIssue_WithTheFieldsAndTheNearestName()
    {
        var issue = Issues(Account(AccountType.UsernamePassword, """{"username":"u","password":"p","pasword":"x"}""")).ShouldHaveSingleItem();

        (issue.Field, issue.Key).ShouldBe(("Credentials[pasword]", "pasword"));
        issue.Message.ShouldBe("pasword is not a field of credentials for UsernamePassword; UsernamePassword takes username, password. Did you mean 'password'?");
    }

    [Fact]
    public void ARequiredField_LeftOutOrEmpty_IsAnIssueOfACreate_NotOfAnEdit()
    {
        var create = Issues(Account(AccountType.AzureServicePrincipal, """{"clientId":"c","tenantId":" ","subscriptionNumber":"s"}"""));
        var edit = Issues(new UpdateDeploymentAccountCommand { Id = 1, AccountType = AccountType.AzureServicePrincipal, Credentials = Json("""{"clientId":"c"}""") });

        create.Select(i => i.Field).ShouldBe(["Credentials[tenantId]", "Credentials[key]"], ignoreOrder: true);
        edit.ShouldBeEmpty();
    }

    [Fact]
    public void ANonTextCredential_IsAnIssue()
    {
        Issues(Account(AccountType.Token, """{"token":42}""")).ShouldHaveSingleItem().Message.ShouldBe("token takes text");
    }

    [Fact]
    public void AnAccountTypeWithoutCredentials_OrNone_IsAnIssueOfACreate()
    {
        Issues(Account(AccountType.AzureSubscription, "{}")).ShouldHaveSingleItem().Field.ShouldBe("AccountType");
        Issues(Account(AccountType.None, "{}")).ShouldHaveSingleItem().Message.ShouldStartWith("Name the type in accountType: one of UsernamePassword, SshKeyPair, Token");
    }

    [Fact]
    public void AnEditWithoutAType_IsFine_UnlessItSendsCredentials()
    {
        Issues(new UpdateDeploymentAccountCommand { Id = 1, Name = "renamed" }).ShouldBeEmpty();
        Issues(new UpdateDeploymentAccountCommand { Id = 1, Credentials = Json("""{"password":"p"}""") }).ShouldHaveSingleItem().Field.ShouldBe("AccountType");
    }

    // ── Feeds ───────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("NuGet Feed")]
    [InlineData("NuGet")]                    // an alias the server still reads (imported feeds)
    [InlineData("Docker Container Registry")]
    public void ACatalogFeedType_OrAnAlias_HasNoIssue(string feedType)
    {
        Issues(new CreateExternalFeedCommand { FeedType = feedType, FeedUri = "https://feed.example", Name = "f" }).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("Nugget Feed", "Did you mean 'NuGet Feed'?")]
    [InlineData("Artifact Thing", null)]
    public void AFeedTypeNotInTheCatalog_IsAnIssue(string feedType, string hint)
    {
        var issue = Issues(new CreateExternalFeedCommand { FeedType = feedType, FeedUri = "https://feed.example" }).ShouldHaveSingleItem();

        issue.Field.ShouldBe("FeedType");
        issue.Message.ShouldStartWith($"'{feedType}' is not a known feedType; use one of: Docker Container Registry, AWS Elastic Container Registry");

        if (hint == null) issue.Message.ShouldNotContain("Did you mean");
        else issue.Message.ShouldEndWith(hint);
    }

    [Fact]
    public void FeedProperties_AreCheckedByTheirType_AndUnknownKeysAreIssues()
    {
        var issues = Issues(new CreateExternalFeedCommand { FeedType = "NuGet Feed", FeedUri = "https://f", Properties = new() { ["DownloadAttempts"] = "three", ["EnhancedMode"] = "yes", ["DownloadRetryBackoffSeconds"] = "", ["ApiVersion"] = "v2" } });

        issues.Select(i => (i.Field, i.Message)).ShouldBe(
        [
            ("Properties[DownloadAttempts]", "DownloadAttempts takes a whole number, not 'three'"),
            ("Properties[EnhancedMode]", "EnhancedMode takes true or false, not 'yes'"),
            ("Properties[ApiVersion]", "ApiVersion is not a field of properties for NuGet Feed; NuGet Feed takes EnhancedMode, DownloadAttempts, DownloadRetryBackoffSeconds.")
        ], ignoreOrder: true);
    }

    [Fact]
    public void AFeedCreate_NeedsItsUri_ExceptAnS3Bucket()
    {
        Issues(new CreateExternalFeedCommand { FeedType = "Helm Feed" }).ShouldHaveSingleItem().Field.ShouldBe("FeedUri");
        Issues(new CreateExternalFeedCommand { FeedType = "AWS S3 Bucket Feed" }).ShouldBeEmpty();
        Issues(new UpdateExternalFeedCommand { Id = 1, FeedType = "Helm Feed" }).ShouldBeEmpty();
    }

    // ── Who is refused ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(true, true, 1, null)]   // an AI agent's own call: refused, never warned
    [InlineData(true, false, 0, 1)]     // a message a handler sends in turn for an agent: saved with warnings
    [InlineData(false, true, 0, 1)]     // a person: saved with warnings
    public async Task OnlyAnAgentsOwnCall_IsRefused_AnyoneElseIsWarned(bool agent, bool submitted, int errors, int? warnings)
    {
        var message = new CreateExternalFeedCommand { FeedType = "Unknown", FeedUri = "https://f" };
        var service = Service(agent, submitted);

        service.AgentErrors(message).Count.ShouldBe(errors);

        if (errors > 0) (await Should.ThrowAsync<ValidationException>(() => service.PrepareForSaveAsync(message, CancellationToken.None))).Errors.ShouldHaveSingleItem().PropertyName.ShouldBe("FeedType");
        else ((await service.PrepareForSaveAsync(message, CancellationToken.None))?.Count).ShouldBe(warnings);
    }

    // The seam: each message's validator refuses what the service finds for an agent; a feed edit is checked against the stored feed instead.
    [Fact]
    public void TheMessageValidators_RefuseAnAgentsCall_AFeedEditIsLeftToTheStoredCheck()
    {
        var service = Service(agent: true, submitted: true, new FakeFeedStore(null));

        new CreateExternalFeedCommandValidator(service).Validate(new CreateExternalFeedCommand { FeedType = "Odd", FeedUri = "https://f" }).Errors.ShouldHaveSingleItem().PropertyName.ShouldBe("FeedType");
        new UpdateExternalFeedCommandValidator(service).Validate(new UpdateExternalFeedCommand { Id = 1, FeedType = "Odd" }).Errors.ShouldBeEmpty();
        new CreateDeploymentAccountCommandValidator(service).Validate(Account(AccountType.Token, """{"tokn":"t"}""")).Errors.Select(e => e.PropertyName).ShouldBe(["Credentials[tokn]", "Credentials[token]"], ignoreOrder: true);
        new UpdateDeploymentAccountCommandValidator(service).Validate(new UpdateDeploymentAccountCommand { Id = 1, Credentials = Json("""{"token":"t"}""") }).Errors.ShouldHaveSingleItem().PropertyName.ShouldBe("AccountType");
    }

    // ── Spelling ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("nuget feed", "NuGet Feed")]
    [InlineData("NUGET", "NuGet")]                                         // an alias keeps the alias's own spelling
    [InlineData("github container registry", "GitHub Container Registry")]
    public async Task AnAgentsFeedType_MatchesIgnoringCase_AndIsSavedInTheCatalogsSpelling(string sent, string saved)
    {
        var agents = new CreateExternalFeedCommand { FeedType = sent, FeedUri = "https://f" };
        var persons = new CreateExternalFeedCommand { FeedType = sent, FeedUri = "https://f" };

        (await Service(agent: true, submitted: true).PrepareForSaveAsync(agents, CancellationToken.None)).ShouldBeNull();
        (await Service(agent: false, submitted: true).PrepareForSaveAsync(persons, CancellationToken.None)).ShouldBeNull();

        (agents.FeedType, persons.FeedType).ShouldBe((saved, sent), "a person's spelling is stored exactly as before");
    }

    // ── Edits of what is stored ─────────────────────────────────────────────

    // An agent sending back an imported feed (a type outside the catalog, a key no page writes) is refused only for what it brings.
    [Theory]
    [InlineData("Weird Feed", "Foo", "1", 0)]          // sent back as stored
    [InlineData("Weird Feed", "Foo", "2", 0)]          // a stored key, another value: still the same key
    [InlineData("Weird Feed", "Bar", "1", 0)]          // a type outside the catalog has no fields to check a key against
    [InlineData("Weirder Feed", "Foo", "1", 1)]        // another type outside the catalog
    [InlineData("NuGet Feed", "Foo", "1", 1)]          // moved to a catalog type: its own keys only
    [InlineData("NuGet Feed", "DownloadAttempts", "3", 0)]
    public async Task AnAgentsFeedEdit_IsRefusedOnlyForTheIssuesItBrings(string feedType, string key, string value, int errors)
    {
        var store = new FakeFeedStore(new JsonObject { ["feedType"] = "Weird Feed", ["properties"] = new JsonObject { ["Foo"] = "1" } });
        var edit = new UpdateExternalFeedCommand { Id = 1, FeedType = feedType, Properties = new() { [key] = value } };

        (await Service(agent: true, submitted: true, store).AgentErrorsAsync(edit, CancellationToken.None)).Count.ShouldBe(errors);
    }

    [Fact]
    public async Task AnAgentsEditOfTheBuiltInFeed_SentBackAsStored_IsNotRefused()
    {
        var store = new FakeFeedStore(new JsonObject { ["feedType"] = "BuiltIn", ["properties"] = new JsonObject { ["StoreId"] = "1", ["RetentionKeepForever"] = "true" } });
        var edit = new UpdateExternalFeedCommand { Id = 1, FeedType = "BuiltIn", Name = "Squid packages", Properties = new() { ["StoreId"] = "1", ["RetentionKeepForever"] = "true" } };
        var service = Service(agent: true, submitted: true, store);

        (await service.AgentErrorsAsync(edit, CancellationToken.None)).ShouldBeEmpty();
        (await service.PrepareForSaveAsync(edit, CancellationToken.None)).ShouldBeNull();
        edit.FeedType.ShouldBe("BuiltIn");
    }

    private sealed class FakeFeedStore(JsonObject stored) : IResourceTypeStore
    {
        public Type EditType => typeof(UpdateExternalFeedCommand);

        public Task<JsonObject> StoredBodyAsync(object edit, CancellationToken ct) => Task.FromResult(stored);
    }

    private static ResourceTypeService Service(bool agent, bool submitted, params IResourceTypeStore[] stores)
    {
        var origin = new Mock<ICallerOriginAccessor>();
        var context = new Mock<IAgentCallContext>();

        origin.SetupGet(o => o.IsAiAgent).Returns(agent);
        context.Setup(c => c.IsSubmitted(It.IsAny<object>())).Returns(submitted);

        return new ResourceTypeService(origin.Object, context.Object, stores);
    }

    [Fact]
    public void Get_AnswersAKindOrOneTypeOfIt_IgnoringCase_AndNullForAnUnknownOne()
    {
        var service = Service(agent: false, submitted: false);

        service.Get("accounts", null)!.Types.Count.ShouldBe(11);
        service.Get("feeds", "docker").ShouldNotBeNull().Types.ShouldHaveSingleItem().Type.ShouldBe("Docker Container Registry");
        service.Get("FEEDS", "nuget feed")!.Discriminator.ShouldBe("feedType");
        service.Get("targets", null).ShouldBeNull();
        service.Get("feeds", "nope").ShouldBeNull();
    }

    private static CreateDeploymentAccountCommand Account(AccountType type, string credentials) => new() { Name = "a", AccountType = type, Credentials = Json(credentials) };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static IReadOnlyList<Squid.Message.Response.SquidWarning> Issues(object message) => ResourceTypeIssues.Of(ResourceTypeSubject.Of(message));
}
