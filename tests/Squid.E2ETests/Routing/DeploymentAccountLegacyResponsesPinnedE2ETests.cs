using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of DeploymentAccountController over HTTP through the real API host on a fresh, isolated Postgres
/// database — successes, missing ids, a permission denial, the connection tests of an account type that is proven only by its targets (so
/// nothing is sent to an external system) — compared with what the unmodified controller on main answered to the same script (captured once
/// and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c> value and write-time timestamps
/// may differ. Responses carry no secret, only whether one is stored.
/// </summary>
[Trait("Category", "E2E")]
public class DeploymentAccountLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<DeploymentAccountLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<DeploymentAccountLegacyResponsesPinnedE2ETests> _fixture;

    public DeploymentAccountLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<DeploymentAccountLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, [EmptyList]);

        var slug = await AssertCreateAnswersWhatMainAnsweredAsync(owner);

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(slug));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript());
    }

    // A created account's slug is random, so the create answer is compared with the slug masked and the slug is pinned in every later answer.
    private async Task<string> AssertCreateAnswersWhatMainAnsweredAsync(string jwt)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/deployment-accounts/create") { Content = new StringContent("{\"spaceId\":1,\"name\":\"pinned-account\",\"accountType\":1,\"credentials\":{\"username\":\"pinned-user\",\"password\":\"pinned-secret\"}}", Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("X-Space-Id", "1");

        using var response = await _fixture.Client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        var slug = Regex.Match(body, "account-[0-9a-f]{32}").Value;
        var headers = response.Headers.Concat(response.Content.Headers).Where(h => h.Key is not ("Deprecation" or "Link")).Select(h => h.Key == "X-Correlation-ID" ? h.Key : $"{h.Key}: {string.Join(",", h.Value)}").OrderBy(h => h, StringComparer.Ordinal);

        $"{(int)response.StatusCode} [{string.Join(" | ", headers)}] {body.Replace(slug, "<slug>")}".ShouldBe(CreatedAnswer);

        return slug;
    }

    private static readonly LegacyPin EmptyList = new LegacyPin("GET", "/api/deployment-accounts/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"deploymentAccounts":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");

    private const string CreatedAnswer = Ok + """ {"data":{"deploymentAccount":{"id":1,"spaceId":1,"name":"pinned-account","slug":"<slug>","accountType":1,"credentials":{"username":"pinned-user","passwordHasValue":true},"environmentIds":[]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""";

    private static IEnumerable<LegacyPin> OwnerScript(string slug)
    {
        yield return new LegacyPin("POST", "/api/deployment-accounts/update", "{\"id\":1,\"spaceId\":1,\"name\":\"pinned-renamed\",\"credentials\":{\"username\":\"pinned-user-2\",\"password\":\"\"}}", Ok + $$$""" {"data":{"deploymentAccount":{"id":1,"spaceId":1,"name":"pinned-renamed","slug":"{{{slug}}}","accountType":1,"credentials":{"username":"pinned-user-2","passwordHasValue":true},"environmentIds":[]}},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/update", "{\"id\":987654,\"spaceId\":1,\"name\":\"missing\"}", Ok + """ {"msg":"DeploymentAccount not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/test", "{\"spaceId\":1,\"accountType\":1,\"credentials\":{\"username\":\"u\",\"password\":\"p\"}}", Ok + """ {"data":{"successful":false,"cause":"A UsernamePassword account can only be proven by a cluster that accepts it, so it cannot be tested on its own. Test the targets that use this account instead.","output":"","identity":null,"verifiable":false,"checkedAt":"<timestamp>"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/1/test", "{\"spaceId\":1}", Ok + """ {"data":{"successful":false,"cause":"A UsernamePassword account can only be proven by a cluster that accepts it, so it cannot be tested on its own. Test the targets that use this account instead.","output":"","identity":null,"verifiable":false,"checkedAt":"<timestamp>"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/987654/test", "{\"spaceId\":1}", Ok + """ {"msg":"Account 987654 was not found in this space","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/1/test-targets", null, Ok + """ {"data":[],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/987654/test-targets", null, Ok + """ {"msg":"Account 987654 was not found in this space","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployment-accounts/list?pageIndex=1&pageSize=10", null, Ok + $$$""" {"data":{"count":1,"deploymentAccounts":[{"id":1,"spaceId":1,"name":"pinned-renamed","slug":"{{{slug}}}","accountType":1,"credentials":{"username":"pinned-user-2","passwordHasValue":true},"environmentIds":[]}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/delete", "{\"ids\":[1,987654]}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/deployment-accounts/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"deploymentAccounts":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("POST", "/api/deployment-accounts/create", "{\"spaceId\":1,\"name\":\"denied\",\"accountType\":1}", Ok + """ {"msg":"Permission denied: AccountCreate. Permission AccountCreate not granted to user Missing permission 'AccountCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'AccountCreate' to their existing role.","code":403,"missingPermission":"AccountCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/deployment-accounts/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: AccountDelete. Permission AccountDelete not granted to user Missing permission 'AccountDelete'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'AccountDelete' to their existing role.","code":403,"missingPermission":"AccountDelete","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
    }
}
