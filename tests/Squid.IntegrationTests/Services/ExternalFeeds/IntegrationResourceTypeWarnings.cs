using System.Text.Json;
using Moq;
using Mediator.Net.Contracts;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.ResourceTypes;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Response;

namespace Squid.IntegrationTests.Services.ExternalFeeds;

/// <summary>
/// Real Postgres, real DI, the real Mediator pipe (validation included): a write that does not match its resource type's catalog entry, from
/// anyone but an AI agent, is saved exactly as before and answered with warnings naming each field; a write that matches has none. Agents are
/// refused instead (unit and E2E tiers).
/// </summary>
public class IntegrationResourceTypeWarnings : IntegrationTestBase<IntegrationResourceTypeWarnings>
{
    private const int SpaceId = 1;

    public IntegrationResourceTypeWarnings() : base("ResourceTypeWarnings", "squid_it_resource_type_warnings")
    {
    }

    [Fact]
    public async Task AFeedTypeOutsideTheCatalog_IsSaved_WithAWarning_AndACatalogTypeHasNone()
    {
        var odd = await SendAsync<CreateExternalFeedCommand, CreateExternalFeedResponse>(Feed("Docker Registry Feedz"));
        var known = await SendAsync<CreateExternalFeedCommand, CreateExternalFeedResponse>(Feed("Docker Container Registry"));

        odd.Warnings.ShouldHaveSingleItem().Field.ShouldBe("FeedType");
        known.Warnings.ShouldBeNull();
        (await FeedTypeAsync(odd.Data.ExternalFeed.Id)).ShouldBe("Docker Registry Feedz", "saved exactly as sent");
    }

    [Fact]
    public async Task AnAccountWithAnUnknownCredentialAndAMissingSecret_IsSaved_WithWarnings_AsItWasBefore()
    {
        var command = new CreateDeploymentAccountCommand { SpaceId = SpaceId, Name = $"acc-{Guid.NewGuid():N}", AccountType = AccountType.AmazonWebServicesAccount, Credentials = JsonDocument.Parse("""{"accessKey":"AKIAIT","region":"eu-west-1"}""").RootElement.Clone() };

        var response = await SendAsync<CreateDeploymentAccountCommand, CreateDeploymentAccountResponse>(command);
        var stored = await Run<IDeploymentAccountDataProvider, string>(async accounts => (await accounts.GetAccountsByIdsAsync([response.Data.DeploymentAccount.Id], CancellationToken.None)).Single().Credentials);

        response.Warnings.Select(w => w.Field).ShouldBe(["Credentials[region]", "Credentials[secretKey]"], ignoreOrder: true);
        ((AwsCredentials)DeploymentAccountCredentialsConverter.Deserialize(AccountType.AmazonWebServicesAccount, stored)).AccessKey.ShouldBe("AKIAIT");
    }

    // The stored side of an agent's feed edit is the real row: sent back as stored it brings nothing, another type outside the catalog does.
    [Fact]
    public async Task AnAgentsFeedEdit_IsCheckedAgainstTheStoredRow()
    {
        var created = await SendAsync<CreateExternalFeedCommand, CreateExternalFeedResponse>(WithProperties(Feed("Docker Registry Feedz"), "Mirror", "eu"));
        var id = created.Data.ExternalFeed.Id;

        var asStored = await AgentErrorsAsync(new UpdateExternalFeedCommand { Id = id, SpaceId = SpaceId, FeedType = "Docker Registry Feedz", Properties = new() { ["Mirror"] = "eu" } });
        var retyped = await AgentErrorsAsync(new UpdateExternalFeedCommand { Id = id, SpaceId = SpaceId, FeedType = "Docker Registry Feedzz", Properties = new() { ["Mirror"] = "eu" } });

        asStored.ShouldBeEmpty();
        retyped.ShouldHaveSingleItem().Field.ShouldBe("FeedType");
    }

    private Task<IReadOnlyList<SquidFieldError>> AgentErrorsAsync(UpdateExternalFeedCommand edit) => Run<IResourceTypeService, IReadOnlyList<SquidFieldError>>(service => service.AgentErrorsAsync(edit, CancellationToken.None), builder => builder.RegisterInstance(Mock.Of<ICallerOriginAccessor>(o => o.IsAiAgent)).As<ICallerOriginAccessor>());

    private static CreateExternalFeedCommand Feed(string feedType) => new() { SpaceId = SpaceId, FeedType = feedType, FeedUri = "https://registry.example", Name = $"feed-{Guid.NewGuid():N}", Slug = $"feed-{Guid.NewGuid():N}" };

    private static CreateExternalFeedCommand WithProperties(CreateExternalFeedCommand command, string key, string value)
    {
        command.Properties = new() { [key] = value };

        return command;
    }

    private Task<TResponse> SendAsync<TCommand, TResponse>(TCommand command) where TCommand : class, ICommand where TResponse : class, IResponse => Run<IMediator, TResponse>(mediator => mediator.SendAsync<TCommand, TResponse>(command));

    private Task<string> FeedTypeAsync(int id) => Run<SquidDbContext, string>(db => db.Set<ExternalFeed>().Where(f => f.Id == id).Select(f => f.FeedType).SingleAsync());
}
