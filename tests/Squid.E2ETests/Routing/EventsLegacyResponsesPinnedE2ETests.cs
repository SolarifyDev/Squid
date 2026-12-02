using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the legacy route of EventsController over HTTP through the real API host on a fresh, isolated Postgres database, reading the
/// audit events the real SaveChanges audit recorded while a project was created and a release made for it — every filter, the keyset cursor
/// and a page size beyond the clamp — compared with what the unmodified controller on main answered to the same script (captured once and
/// pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and write-time timestamps may differ.
/// </summary>
[Trait("Category", "E2E")]
public class EventsLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<EventsLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<EventsLegacyResponsesPinnedE2ETests> _fixture;

    public EventsLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<EventsLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var world = await DeliverySeed.CreateAsync(_fixture, "pinned");

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, Script(world));
    }

    private static IEnumerable<LegacyPin> Script(DeliveryWorld world)
    {
        yield return new LegacyPin("GET", $"/api/events/list?projectId={world.ProjectId}", null, Ok + """ {"data":{"events":[{"id":6,"category":2,"categoryName":"Document modified","messageTemplate":"{Document} was modified","referencesJson":"{\"Name\": \"pinned-project\", \"DocumentId\": 1, \"DocumentType\": \"Project\"}","spaceId":1,"projectId":1,"releaseId":null,"deploymentId":null,"environmentId":null,"machineId":null,"serverTaskId":null,"documentId":1,"userId":null,"username":"system","establishedWith":0,"establishedWithName":"Server","userAgent":null,"occurred":"<timestamp>","apiKeyId":null,"apiKeyHint":null},{"id":5,"category":1,"categoryName":"Document created","messageTemplate":"{Document} was created","referencesJson":"{\"Name\": \"Default\", \"DocumentId\": 1, \"DocumentType\": \"Channel\"}","spaceId":1,"projectId":1,"releaseId":null,"deploymentId":null,"environmentId":null,"machineId":null,"serverTaskId":null,"documentId":1,"userId":null,"username":"system","establishedWith":0,"establishedWithName":"Server","userAgent":null,"occurred":"<timestamp>","apiKeyId":null,"apiKeyHint":null},{"id":3,"category":1,"categoryName":"Document created","messageTemplate":"{Document} was created","referencesJson":"{\"Name\": \"pinned-project\", \"DocumentId\": 1, \"DocumentType\": \"Project\"}","spaceId":1,"projectId":1,"releaseId":null,"deploymentId":null,"environmentId":null,"machineId":null,"serverTaskId":null,"documentId":1,"userId":null,"username":"system","establishedWith":0,"establishedWithName":"Server","userAgent":null,"occurred":"<timestamp>","apiKeyId":null,"apiKeyHint":null}],"nextCursor":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/events/list?projectId={world.ProjectId}&take=1", null, Ok + """ {"data":{"events":[{"id":6,"category":2,"categoryName":"Document modified","messageTemplate":"{Document} was modified","referencesJson":"{\"Name\": \"pinned-project\", \"DocumentId\": 1, \"DocumentType\": \"Project\"}","spaceId":1,"projectId":1,"releaseId":null,"deploymentId":null,"environmentId":null,"machineId":null,"serverTaskId":null,"documentId":1,"userId":null,"username":"system","establishedWith":0,"establishedWithName":"Server","userAgent":null,"occurred":"<timestamp>","apiKeyId":null,"apiKeyHint":null}],"nextCursor":6,"hasMore":true},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/events/list?projectId={world.ProjectId}&take=1&beforeId=999999", null, Ok + """ {"data":{"events":[{"id":6,"category":2,"categoryName":"Document modified","messageTemplate":"{Document} was modified","referencesJson":"{\"Name\": \"pinned-project\", \"DocumentId\": 1, \"DocumentType\": \"Project\"}","spaceId":1,"projectId":1,"releaseId":null,"deploymentId":null,"environmentId":null,"machineId":null,"serverTaskId":null,"documentId":1,"userId":null,"username":"system","establishedWith":0,"establishedWithName":"Server","userAgent":null,"occurred":"<timestamp>","apiKeyId":null,"apiKeyHint":null}],"nextCursor":6,"hasMore":true},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/events/list?projectId={world.ProjectId}&documentType=Channel", null, Ok + """ {"data":{"events":[{"id":5,"category":1,"categoryName":"Document created","messageTemplate":"{Document} was created","referencesJson":"{\"Name\": \"Default\", \"DocumentId\": 1, \"DocumentType\": \"Channel\"}","spaceId":1,"projectId":1,"releaseId":null,"deploymentId":null,"environmentId":null,"machineId":null,"serverTaskId":null,"documentId":1,"userId":null,"username":"system","establishedWith":0,"establishedWithName":"Server","userAgent":null,"occurred":"<timestamp>","apiKeyId":null,"apiKeyHint":null}],"nextCursor":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/events/list?environmentId={world.EnvironmentId}&take=500", null, Ok + """ {"data":{"events":[{"id":2,"category":1,"categoryName":"Document created","messageTemplate":"{Document} was created","referencesJson":"{\"Name\": \"pinned-environment\", \"DocumentId\": 1, \"DocumentType\": \"Environment\"}","spaceId":1,"projectId":null,"releaseId":null,"deploymentId":null,"environmentId":1,"machineId":null,"serverTaskId":null,"documentId":1,"userId":null,"username":"system","establishedWith":0,"establishedWithName":"Server","userAgent":null,"occurred":"<timestamp>","apiKeyId":null,"apiKeyHint":null}],"nextCursor":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/events/list?projectId=987654", null, Ok + """ {"data":{"events":[],"nextCursor":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/events/list?releaseId=987654&deploymentId=987654&machineId=987654&documentId=987654", null, Ok + """ {"data":{"events":[],"nextCursor":null,"hasMore":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
