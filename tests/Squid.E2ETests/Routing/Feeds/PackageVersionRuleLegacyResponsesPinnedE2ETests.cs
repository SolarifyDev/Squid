using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing.Feeds;

/// <summary>
/// High fidelity: every legacy route of PackageVersionRuleController over HTTP through the real API host on a fresh, isolated Postgres database —
/// the default rule, saved rules, an invalid template, a missing package id, a missing feed, a permission denial — compared with what the
/// unmodified controller on main answered to the same script (captured once and pinned here). Only the deprecation headers a migration adds and
/// the per-request <c>X-Correlation-ID</c> value may differ. The space's built-in feed is feed 1, provisioned with the database.
/// </summary>
[Trait("Category", "E2E")]
public class PackageVersionRuleLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<PackageVersionRuleLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<PackageVersionRuleLegacyResponsesPinnedE2ETests> _fixture;

    public PackageVersionRuleLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<PackageVersionRuleLegacyResponsesPinnedE2ETests> fixture)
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
        yield return new LegacyPin("GET", "/api/package-version-rules?feedId=1&packageId=Acme.Web", null, Ok + """ {"data":{"feedId":1,"packageId":"Acme.Web","versionTemplate":"1.0.{counter}","isDefault":true},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-version-rules/list?feedId=1", null, Ok + """ {"data":{"rules":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-version-rules/set", "{\"feedId\":1,\"packageId\":\"Acme.Web\",\"versionTemplate\":\"2.0.{counter}\"}", Ok + """ {"data":{"feedId":1,"packageId":"Acme.Web","versionTemplate":"2.0.{counter}","isDefault":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-version-rules/set", "{\"feedId\":1,\"packageId\":\" acme.web \",\"versionTemplate\":\"3.0.{counter}\"}", Ok + """ {"data":{"feedId":1,"packageId":"Acme.Web","versionTemplate":"3.0.{counter}","isDefault":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-version-rules/set", "{\"feedId\":1,\"packageId\":\"Acme.Api\",\"versionTemplate\":\"1.{nope}\"}", Ok + """ {"msg":"Version token '{nope}' is not known. Known tokens: counter, date, file.version, git.sha, input, source.version","code":400,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/package-version-rules/set", "{\"feedId\":1,\"packageId\":\"\",\"versionTemplate\":\"1.0.{counter}\"}", Ok + """ {"msg":"PackageId is required","code":400,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":[]}""");
        yield return new LegacyPin("POST", "/api/package-version-rules/set", "{\"feedId\":987654,\"packageId\":\"Acme.Web\",\"versionTemplate\":\"1.0.{counter}\"}", Ok + """ {"msg":"Feed 987654 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-version-rules?feedId=1&packageId=ACME.WEB", null, Ok + """ {"data":{"feedId":1,"packageId":"Acme.Web","versionTemplate":"3.0.{counter}","isDefault":false},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-version-rules?feedId=987654&packageId=Acme.Web", null, Ok + """ {"msg":"Feed 987654 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-version-rules/list?feedId=1", null, Ok + """ {"data":{"rules":[{"feedId":1,"packageId":"Acme.Web","versionTemplate":"3.0.{counter}","isDefault":false}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-version-rules/list?feedId=987654", null, Ok + """ {"msg":"Feed 987654 was not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("POST", "/api/package-version-rules/set", "{\"feedId\":1,\"packageId\":\"Acme.Web\",\"versionTemplate\":\"9.0.{counter}\"}", Ok + """ {"msg":"Permission denied: FeedEdit. Permission FeedEdit not granted to user Missing permission 'FeedEdit'. Built-in roles that grant it: Space Owner, Agent Publisher. Assign one of these roles to the API key user, or add 'FeedEdit' to their existing role.","code":403,"missingPermission":"FeedEdit","suggestedRoles":["Space Owner","Agent Publisher"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/package-version-rules/list?feedId=1", null, Ok + """ {"data":{"rules":[{"feedId":1,"packageId":"Acme.Web","versionTemplate":"3.0.{counter}","isDefault":false}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
