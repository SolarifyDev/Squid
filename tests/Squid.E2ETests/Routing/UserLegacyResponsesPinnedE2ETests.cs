using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the legacy user list of UserController over HTTP through the real API host on a fresh, isolated Postgres database, for an
/// administrator and for a person without a role, compared with what the unmodified controller on main answered (captured once and pinned
/// here). Only the deprecation headers a migration adds, the per-request X-Correlation-ID value and the additive twoFactorEnabled flag on
/// UserAccountDto (added with two-factor authentication) may differ.
/// </summary>
[Trait("Category", "E2E")]
public class UserLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<UserLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<UserLegacyResponsesPinnedE2ETests> _fixture;

    public UserLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<UserLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, "pinned-admin");
        var person = await IdentityTestUsers.CreatePersonAsync(_fixture, "pinned-person");

        await LegacyResponsePins.AssertAsync(_fixture.Client, admin.Jwt, 1, AdministratorScript(FixtureUserName()));
        await LegacyResponsePins.AssertAsync(_fixture.Client, person.Jwt, 1, PersonScript());
    }

    // The fixture's own caller is created before the script under a random name: the one value of the list the script does not choose.
    private string FixtureUserName() => "api-host-e2e-" + _fixture.Credentials.ApiKey["api-host-e2e-key-".Length..];

    private static IEnumerable<LegacyPin> AdministratorScript(string fixtureUser)
    {
        yield return new LegacyPin("GET", "/api/users/list", null, $$"""200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"id":1,"userName":"admin","displayName":"Administrator","isSystem":false,"isDisabled":false,"isService":false,"twoFactorEnabled":false,"createdDate":"<timestamp>"},{"id":2,"userName":"{{fixtureUser}}","displayName":"{{fixtureUser}}","isSystem":false,"isDisabled":false,"isService":false,"twoFactorEnabled":false,"createdDate":"<timestamp>"},{"id":3,"userName":"pinned-admin","displayName":"pinned-admin","isSystem":false,"isDisabled":false,"isService":false,"twoFactorEnabled":false,"createdDate":"<timestamp>"},{"id":4,"userName":"pinned-person","displayName":"pinned-person","isSystem":false,"isDisabled":false,"isService":false,"twoFactorEnabled":false,"createdDate":"<timestamp>"}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> PersonScript()
    {
        yield return new LegacyPin("GET", "/api/users/list", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: UserView. No roles assigned to user's teams Missing permission 'UserView'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'UserView' to their existing role.","code":403,"missingPermission":"UserView","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
    }
}
