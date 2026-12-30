using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the legacy routes of AccountController that gain canonical successors (me, change-password, user status) and the login route,
/// over HTTP through the real API host on a fresh, isolated Postgres database — successes, wrong and too-short passwords, another person's
/// password, missing users, disabling oneself, a permission denial — compared with what the unmodified controller on main answered to the same
/// script (captured once and pinned here). Only the deprecation headers a migration adds, the per-request X-Correlation-ID value, the
/// additive twoFactorEnabled flag on UserAccountDto (added with two-factor authentication) and the new sign-in in the answer to a person's
/// own password change (added since; the change ends the one the script runs with, so it comes last) may differ.
/// </summary>
[Trait("Category", "E2E")]
public class AccountLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<AccountLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<AccountLegacyResponsesPinnedE2ETests> _fixture;

    public AccountLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<AccountLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, "pinned-admin");
        var person = await IdentityTestUsers.CreatePersonAsync(_fixture, "pinned-person");
        var adminId = await IdentityTestUsers.UserIdAsync(_fixture, "pinned-admin");
        var personId = await IdentityTestUsers.UserIdAsync(_fixture, "pinned-person");

        await LegacyResponsePins.AssertAsync(_fixture.Client, person.Jwt, 1, PersonScript(adminId, personId));
        await LegacyResponsePins.AssertAsync(_fixture.Client, admin.Jwt, 1, AdministratorScript(adminId, personId));
    }

    private static IEnumerable<LegacyPin> PersonScript(int adminId, int personId)
    {
        yield return new LegacyPin("GET", "/auth/me", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":4,"userName":"pinned-person","displayName":"pinned-person","isSystem":false,"isDisabled":false,"isService":false,"twoFactorEnabled":false,"createdDate":"<timestamp>"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/auth/change-password", $"{{\"userId\":{personId},\"currentPassword\":\"wrong-password\",\"newPassword\":\"abcdef\"}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Current password is incorrect","code":401,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/auth/change-password", $"{{\"userId\":{personId},\"currentPassword\":\"123456\",\"newPassword\":\"123\"}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"New password must be at least 6 characters","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/auth/change-password", $"{{\"userId\":{adminId},\"newPassword\":\"abcdef\"}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: UserEdit. No roles assigned to user's teams Missing permission 'UserEdit'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'UserEdit' to their existing role.","code":403,"missingPermission":"UserEdit","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", $"/auth/users/{adminId}/status", "{\"isDisabled\":true}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: UserEdit. No roles assigned to user's teams Missing permission 'UserEdit'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'UserEdit' to their existing role.","code":403,"missingPermission":"UserEdit","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/auth/login", "{\"userName\":\"pinned-person\",\"password\":\"wrong-password\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Invalid username or password","code":401,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> AdministratorScript(int adminId, int personId)
    {
        yield return new LegacyPin("POST", "/auth/users/987654/status", "{\"isDisabled\":true}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"User 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", $"/auth/users/{adminId}/status", "{\"isDisabled\":true}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Cannot disable your own account","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", $"/auth/users/{personId}/status", "{\"isDisabled\":false}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/auth/change-password", "{\"userId\":987654,\"newPassword\":\"abcdef\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"User 987654 not found","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/auth/change-password", $"{{\"userId\":{personId},\"newPassword\":\"abcdef1\"}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/auth/me", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"id":3,"userName":"pinned-admin","displayName":"pinned-admin","isSystem":false,"isDisabled":false,"isService":false,"twoFactorEnabled":false,"createdDate":"<timestamp>"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/auth/change-password", $"{{\"userId\":{adminId},\"currentPassword\":\"123456\",\"newPassword\":\"123456\"}}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"accessToken":"<sign-in>","expiresAtUtc":"<timestamp>"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
