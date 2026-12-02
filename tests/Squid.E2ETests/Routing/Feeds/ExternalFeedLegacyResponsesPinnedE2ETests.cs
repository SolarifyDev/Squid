using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: every legacy route of ExternalFeedController over HTTP through the real API host on a fresh, isolated Postgres database —
/// creates, updates (the stored password kept when none is sent), missing ids, the built-in feed's guards, connection tests, package searches
/// and notes that need no upstream (one package per notes request: main reads several in parallel over one DbContext, which can fail under load), a permission denial — compared with what the unmodified controller on main answered to the same script
/// (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and write-time
/// timestamps may differ. The space's built-in feed is feed 1, provisioned with the database; the first feed created is feed 3.
/// </summary>
[Trait("Category", "E2E")]
public class ExternalFeedLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<ExternalFeedLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<ExternalFeedLegacyResponsesPinnedE2ETests> _fixture;

    public ExternalFeedLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<ExternalFeedLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        var viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner.Jwt, 1, OwnerScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer.Jwt, 1, ViewerScript());
    }

    private static IEnumerable<LegacyPin> OwnerScript()
    {
        yield return new LegacyPin("GET", "/api/external-feeds/list", null, Ok + """ {"data":{"count":1,"externalFeeds":[{"id":1,"feedType":"BuiltIn","properties":{},"feedUri":"","username":null,"passwordHasValue":false,"name":"Built-in feed","slug":"builtin","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":8888}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/create", "{\"spaceId\":1,\"feedType\":\"Helm\",\"feedUri\":\"http://127.0.0.1:9/charts\",\"username\":\"reader\",\"password\":\"s3cret\",\"name\":\"Charts\",\"slug\":\"charts\"}", Ok + """ {"data":{"externalFeed":{"id":3,"feedType":"Helm","properties":{},"feedUri":"http://127.0.0.1:9/charts","username":"reader","passwordHasValue":true,"name":"Charts","slug":"charts","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/create", "{\"spaceId\":1,\"feedType\":\"NuGet\",\"feedUri\":\"http://127.0.0.1:9/nuget\",\"name\":\"Nugets\",\"slug\":\"nugets\"}", Ok + """ {"data":{"externalFeed":{"id":4,"feedType":"NuGet","properties":{},"feedUri":"http://127.0.0.1:9/nuget","username":null,"passwordHasValue":false,"name":"Nugets","slug":"nugets","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/create", "{\"spaceId\":1,\"feedType\":\"BuiltIn\",\"name\":\"Second built-in\"}", Ok + """ {"msg":"The built-in feed type is reserved: each space gets its built-in feed automatically and cannot have a second one","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/update", "{\"id\":3,\"spaceId\":1,\"feedType\":\"Helm\",\"feedUri\":\"http://127.0.0.1:9/charts2\",\"username\":\"reader\",\"passwordNewValue\":\"\",\"name\":\"Charts renamed\",\"slug\":\"charts\"}", Ok + """ {"data":{"externalFeed":{"id":3,"feedType":"Helm","properties":{},"feedUri":"http://127.0.0.1:9/charts2","username":"reader","passwordHasValue":true,"name":"Charts renamed","slug":"charts","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/update", "{\"id\":987654,\"spaceId\":1,\"feedType\":\"Helm\",\"name\":\"missing\"}", Ok + """ {"msg":"ExternalFeed not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/update", "{\"id\":1,\"spaceId\":1,\"feedType\":\"Helm\",\"name\":\"not built-in\"}", Ok + """ {"msg":"The type of feed 1 cannot be changed from 'BuiltIn' to 'Helm': the built-in feed type is fixed","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/external-feeds/list?pageIndex=2&pageSize=1", null, Ok + """ {"data":{"count":3,"externalFeeds":[{"id":4,"feedType":"NuGet","properties":{},"feedUri":"http://127.0.0.1:9/nuget","username":null,"passwordHasValue":false,"name":"Nugets","slug":"nugets","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/test", "{\"id\":987654}", Ok + """ {"data":{"success":false,"message":"Feed not found."},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/test", "{\"id\":1}", Ok + """ {"data":{"success":true,"message":"The built-in feed is part of this server."},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/external-feeds/search-packages?feedId=1&query=acme", null, Ok + """ {"data":{"packages":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/external-feeds/search-packages?feedId=987654&query=acme", null, Ok + """ {"data":{"packages":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/external-feeds/package-versions?feedId=1&packageId=Acme.Web", null, Ok + """ {"data":{"versions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/package-notes", "{\"packages\":[{\"feedId\":987654,\"packageId\":\"Acme.Web\",\"version\":\"1.0.0\"}]}", Ok + """ {"data":{"packages":[{"feedId":987654,"packageId":"Acme.Web","version":"1.0.0","succeeded":false,"notes":null,"failureReason":"Feed not found","published":null}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/delete", "{\"ids\":[4,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/delete", "{\"ids\":[1]}", Ok + """ {"msg":"Feed 1 is the space's built-in package feed and cannot be deleted","code":409,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/external-feeds/list", null, Ok + """ {"data":{"count":2,"externalFeeds":[{"id":1,"feedType":"BuiltIn","properties":{},"feedUri":"","username":null,"passwordHasValue":false,"name":"Built-in feed","slug":"builtin","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":8888},{"id":3,"feedType":"Helm","properties":{},"feedUri":"http://127.0.0.1:9/charts2","username":"reader","passwordHasValue":true,"name":"Charts renamed","slug":"charts","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("POST", "/api/external-feeds/create", "{\"spaceId\":1,\"feedType\":\"Helm\",\"name\":\"denied\"}", Ok + """ {"msg":"Permission denied: FeedEdit. Permission FeedEdit not granted to user Missing permission 'FeedEdit'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'FeedEdit' to their existing role.","code":403,"missingPermission":"FeedEdit","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/external-feeds/delete", "{\"ids\":[3]}", Ok + """ {"msg":"Permission denied: FeedEdit. Permission FeedEdit not granted to user Missing permission 'FeedEdit'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'FeedEdit' to their existing role.","code":403,"missingPermission":"FeedEdit","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/external-feeds/list", null, Ok + """ {"data":{"count":2,"externalFeeds":[{"id":1,"feedType":"BuiltIn","properties":{},"feedUri":"","username":null,"passwordHasValue":false,"name":"Built-in feed","slug":"builtin","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":8888},{"id":3,"feedType":"Helm","properties":{},"feedUri":"http://127.0.0.1:9/charts2","username":"reader","passwordHasValue":true,"name":"Charts renamed","slug":"charts","packageAcquisitionLocationOptions":[],"spaceId":1,"lastModifiedDate":"<timestamp>","lastModifiedBy":3}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
