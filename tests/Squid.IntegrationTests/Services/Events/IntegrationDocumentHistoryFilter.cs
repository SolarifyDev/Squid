using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Events;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Events;

namespace Squid.IntegrationTests.Services.Events;

/// <summary>
/// Real Postgres, real DI, through the mediator: every audited document's events carry the document's id, and the events
/// list filtered by document type + id returns exactly that document's history — not a namesake, not another type's
/// document with the same id, and not events recorded before the id was stored.
/// </summary>
[Collection("EventsAudit")]
public class IntegrationDocumentHistoryFilter : IntegrationTestBase<IntegrationDocumentHistoryFilter>
{
    private const int SpaceId = 890;

    public IntegrationDocumentHistoryFilter() : base("DocumentHistoryFilter", "squid_it_document_history")
    {
    }

    private Task<int> CreateAccountAsync(string name) => Run<IDeploymentAccountService, int>(async service => (await service.CreateAsync(new CreateDeploymentAccountCommand
    {
        SpaceId = SpaceId, Name = name, AccountType = AccountType.Token, Credentials = JsonDocument.Parse("""{"token":"t"}""").RootElement
    }, CancellationToken.None)).DeploymentAccount.Id);

    private Task RenameAccountAsync(int id, string name) => Run<IDeploymentAccountService>(service => service.UpdateAsync(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, Name = name, AccountType = AccountType.Token }, CancellationToken.None));

    private Task RecordAsync(string documentType, int? documentId, string name) => Run<IEventService, IUnitOfWork>(async (events, unitOfWork) =>
    {
        await events.RecordAsync(new RecordEventRequest { Category = EventCategory.DocumentModified, SpaceId = SpaceId, DocumentId = documentId, References = new DocumentEventReferences { DocumentType = documentType, Name = name, DocumentId = documentId } });
        await unitOfWork.SaveChangesAsync();
    });

    private Task<GetEventsResponse> ListAsync(GetEventsRequest request) => Run<IMediator, GetEventsResponse>(mediator => mediator.RequestAsync<GetEventsRequest, GetEventsResponse>(request));

    [Fact]
    public async Task FilteringByDocumentTypeAndId_ListsExactlyThatDocumentsHistory()
    {
        var accountId = await CreateAccountAsync("Shared name");
        var namesakeId = await CreateAccountAsync("Shared name");
        await RenameAccountAsync(accountId, "Shared name (renamed)");

        await RecordAsync("DeploymentAccount", null, "Shared name");     // recorded before ids were stored
        await RecordAsync("Certificate", accountId, "Same id, other type");

        var page = (await ListAsync(new GetEventsRequest { SpaceId = SpaceId, DocumentType = "DeploymentAccount", DocumentId = accountId })).Data;

        page.Events.Select(e => e.Category).ShouldBe(new[] { (int)EventCategory.DocumentModified, (int)EventCategory.DocumentCreated });
        page.Events.ShouldAllBe(e => e.DocumentId == accountId);
        page.Events.ShouldAllBe(e => JsonSerializer.Deserialize<DocumentEventReferences>(e.ReferencesJson, (JsonSerializerOptions)null).DocumentId == accountId);
        namesakeId.ShouldNotBe(accountId);
    }

    [Fact]
    public async Task FilteringByDocumentTypeAlone_ListsEveryDocumentOfThatType_AndNoOther()
    {
        await RecordAsync("ExternalFeed", 1, "Feed one");
        await RecordAsync("ExternalFeed", 2, "Feed two");
        await RecordAsync("Channel", 1, "Channel one");

        var page = (await ListAsync(new GetEventsRequest { SpaceId = SpaceId, DocumentType = "ExternalFeed" })).Data;

        page.Events.Select(e => e.DocumentId).ShouldBe(new int?[] { 2, 1 });
    }
}
