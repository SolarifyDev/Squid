using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the legacy bootstrap-key rotation route of SystemController over HTTP through the real API host on a fresh, isolated Postgres
/// database — an unknown surface, rotations with no active key, a permission denial — compared with what the unmodified controller on main
/// answered (captured once and pinned here). Only the deprecation headers a migration adds and the per-request X-Correlation-ID value may
/// differ.
/// </summary>
[Trait("Category", "E2E")]
public class SystemLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<SystemLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<SystemLegacyResponsesPinnedE2ETests> _fixture;

    public SystemLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<SystemLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, "pinned-admin");
        var person = await IdentityTestUsers.CreatePersonAsync(_fixture, "pinned-person");

        await LegacyResponsePins.AssertAsync(_fixture.Client, admin.Jwt, 1, AdministratorScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, person.Jwt, 1, PersonScript());
    }

    private static IEnumerable<LegacyPin> AdministratorScript()
    {
        yield return new LegacyPin("POST", "/system/bootstrap-keys/rotate", "{\"surface\":\"NoSuchSurface\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Unsupported bootstrap surface 'NoSuchSurface'. Expected 'Tentacle' or 'KubernetesAgent'. (Parameter 'surface')","code":500,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/system/bootstrap-keys/rotate", "{\"surface\":\"Tentacle\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"description":"Tentacle install bootstrap (system-shared, rotate via admin endpoint)","disabledCount":0},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/system/bootstrap-keys/rotate", "{\"surface\":\"kubernetesagent\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"description":"Kubernetes Agent install bootstrap (system-shared, rotate via admin endpoint)","disabledCount":0},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> PersonScript()
    {
        yield return new LegacyPin("POST", "/system/bootstrap-keys/rotate", "{\"surface\":\"Tentacle\"}", """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"msg":"Permission denied: AdministerSystem. No roles assigned to user's teams Missing permission 'AdministerSystem'. Built-in roles that grant it: System Administrator. Assign one of these roles to the API key user, or add 'AdministerSystem' to their existing role.","code":403,"missingPermission":"AdministerSystem","suggestedRoles":["System Administrator"],"errorKind":null,"fieldErrors":null}""");
    }
}
