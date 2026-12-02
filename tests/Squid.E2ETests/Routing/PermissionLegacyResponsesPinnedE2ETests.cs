using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: both legacy routes of PermissionController (read by the web UI at startup) over HTTP through the real API host on a fresh,
/// isolated Postgres database, for an administrator and for a person without a role, compared with what the unmodified controller on main
/// answered (captured once and pinned here). Only the deprecation headers a migration adds and the per-request X-Correlation-ID value may
/// differ.
/// </summary>
[Trait("Category", "E2E")]
public class PermissionLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<PermissionLegacyResponsesPinnedE2ETests>>
{
    private readonly ApiHostE2EFixture<PermissionLegacyResponsesPinnedE2ETests> _fixture;

    public PermissionLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<PermissionLegacyResponsesPinnedE2ETests> fixture)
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
        yield return new LegacyPin("GET", "/api/permissions/all", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"name":"ProjectView","scope":"SpaceOnly"},{"name":"ProjectCreate","scope":"SpaceOnly"},{"name":"ProjectEdit","scope":"SpaceOnly"},{"name":"ProjectDelete","scope":"SpaceOnly"},{"name":"ProcessView","scope":"SpaceOnly"},{"name":"ProcessEdit","scope":"SpaceOnly"},{"name":"VariableView","scope":"SpaceOnly"},{"name":"VariableEdit","scope":"SpaceOnly"},{"name":"ReleaseView","scope":"SpaceOnly"},{"name":"ReleaseCreate","scope":"SpaceOnly"},{"name":"ReleaseEdit","scope":"SpaceOnly"},{"name":"ReleaseDelete","scope":"SpaceOnly"},{"name":"DeploymentView","scope":"SpaceOnly"},{"name":"DeploymentCreate","scope":"SpaceOnly"},{"name":"DeploymentDelete","scope":"SpaceOnly"},{"name":"EnvironmentView","scope":"SpaceOnly"},{"name":"EnvironmentCreate","scope":"SpaceOnly"},{"name":"EnvironmentEdit","scope":"SpaceOnly"},{"name":"EnvironmentDelete","scope":"SpaceOnly"},{"name":"MachineView","scope":"SpaceOnly"},{"name":"MachineCreate","scope":"SpaceOnly"},{"name":"MachineEdit","scope":"SpaceOnly"},{"name":"MachineDelete","scope":"SpaceOnly"},{"name":"AccountView","scope":"SpaceOnly"},{"name":"AccountCreate","scope":"SpaceOnly"},{"name":"AccountEdit","scope":"SpaceOnly"},{"name":"AccountDelete","scope":"SpaceOnly"},{"name":"FeedView","scope":"SpaceOnly"},{"name":"FeedEdit","scope":"SpaceOnly"},{"name":"LifecycleView","scope":"SpaceOnly"},{"name":"LifecycleCreate","scope":"SpaceOnly"},{"name":"LifecycleEdit","scope":"SpaceOnly"},{"name":"LifecycleDelete","scope":"SpaceOnly"},{"name":"ChannelView","scope":"SpaceOnly"},{"name":"ChannelCreate","scope":"SpaceOnly"},{"name":"ChannelEdit","scope":"SpaceOnly"},{"name":"ChannelDelete","scope":"SpaceOnly"},{"name":"TaskView","scope":"Mixed"},{"name":"TaskCreate","scope":"Mixed"},{"name":"TaskCancel","scope":"Mixed"},{"name":"InterruptionView","scope":"SpaceOnly"},{"name":"InterruptionSubmit","scope":"SpaceOnly"},{"name":"TeamView","scope":"Mixed"},{"name":"TeamCreate","scope":"Mixed"},{"name":"TeamEdit","scope":"Mixed"},{"name":"TeamDelete","scope":"Mixed"},{"name":"UserView","scope":"SystemOnly"},{"name":"UserEdit","scope":"SystemOnly"},{"name":"UserRoleView","scope":"SystemOnly"},{"name":"UserRoleEdit","scope":"SystemOnly"},{"name":"SpaceView","scope":"SystemOnly"},{"name":"SpaceCreate","scope":"SystemOnly"},{"name":"SpaceEdit","scope":"SystemOnly"},{"name":"SpaceDelete","scope":"SystemOnly"},{"name":"AdministerSystem","scope":"SystemOnly"},{"name":"InterruptionSubmitOverride","scope":"SpaceOnly"}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/permissions/me", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"userId":3,"permissions":["AdministerSystem","SpaceCreate","SpaceDelete","SpaceEdit","SpaceView","TaskCancel","TaskCreate","TaskView","TeamCreate","TeamDelete","TeamEdit","TeamView","UserEdit","UserRoleEdit","UserRoleView","UserView","AccountCreate","AccountDelete","AccountEdit","AccountView","ChannelCreate","ChannelDelete","ChannelEdit","ChannelView","DeploymentCreate","DeploymentDelete","DeploymentView","EnvironmentCreate","EnvironmentDelete","EnvironmentEdit","EnvironmentView","FeedEdit","FeedView","InterruptionSubmit","InterruptionSubmitOverride","InterruptionView","LifecycleCreate","LifecycleDelete","LifecycleEdit","LifecycleView","MachineCreate","MachineDelete","MachineEdit","MachineView","ProcessEdit","ProcessView","ProjectCreate","ProjectDelete","ProjectEdit","ProjectView","ReleaseCreate","ReleaseDelete","ReleaseEdit","ReleaseView","VariableEdit","VariableView"]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> PersonScript()
    {
        yield return new LegacyPin("GET", "/api/permissions/all", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":[{"name":"ProjectView","scope":"SpaceOnly"},{"name":"ProjectCreate","scope":"SpaceOnly"},{"name":"ProjectEdit","scope":"SpaceOnly"},{"name":"ProjectDelete","scope":"SpaceOnly"},{"name":"ProcessView","scope":"SpaceOnly"},{"name":"ProcessEdit","scope":"SpaceOnly"},{"name":"VariableView","scope":"SpaceOnly"},{"name":"VariableEdit","scope":"SpaceOnly"},{"name":"ReleaseView","scope":"SpaceOnly"},{"name":"ReleaseCreate","scope":"SpaceOnly"},{"name":"ReleaseEdit","scope":"SpaceOnly"},{"name":"ReleaseDelete","scope":"SpaceOnly"},{"name":"DeploymentView","scope":"SpaceOnly"},{"name":"DeploymentCreate","scope":"SpaceOnly"},{"name":"DeploymentDelete","scope":"SpaceOnly"},{"name":"EnvironmentView","scope":"SpaceOnly"},{"name":"EnvironmentCreate","scope":"SpaceOnly"},{"name":"EnvironmentEdit","scope":"SpaceOnly"},{"name":"EnvironmentDelete","scope":"SpaceOnly"},{"name":"MachineView","scope":"SpaceOnly"},{"name":"MachineCreate","scope":"SpaceOnly"},{"name":"MachineEdit","scope":"SpaceOnly"},{"name":"MachineDelete","scope":"SpaceOnly"},{"name":"AccountView","scope":"SpaceOnly"},{"name":"AccountCreate","scope":"SpaceOnly"},{"name":"AccountEdit","scope":"SpaceOnly"},{"name":"AccountDelete","scope":"SpaceOnly"},{"name":"FeedView","scope":"SpaceOnly"},{"name":"FeedEdit","scope":"SpaceOnly"},{"name":"LifecycleView","scope":"SpaceOnly"},{"name":"LifecycleCreate","scope":"SpaceOnly"},{"name":"LifecycleEdit","scope":"SpaceOnly"},{"name":"LifecycleDelete","scope":"SpaceOnly"},{"name":"ChannelView","scope":"SpaceOnly"},{"name":"ChannelCreate","scope":"SpaceOnly"},{"name":"ChannelEdit","scope":"SpaceOnly"},{"name":"ChannelDelete","scope":"SpaceOnly"},{"name":"TaskView","scope":"Mixed"},{"name":"TaskCreate","scope":"Mixed"},{"name":"TaskCancel","scope":"Mixed"},{"name":"InterruptionView","scope":"SpaceOnly"},{"name":"InterruptionSubmit","scope":"SpaceOnly"},{"name":"TeamView","scope":"Mixed"},{"name":"TeamCreate","scope":"Mixed"},{"name":"TeamEdit","scope":"Mixed"},{"name":"TeamDelete","scope":"Mixed"},{"name":"UserView","scope":"SystemOnly"},{"name":"UserEdit","scope":"SystemOnly"},{"name":"UserRoleView","scope":"SystemOnly"},{"name":"UserRoleEdit","scope":"SystemOnly"},{"name":"SpaceView","scope":"SystemOnly"},{"name":"SpaceCreate","scope":"SystemOnly"},{"name":"SpaceEdit","scope":"SystemOnly"},{"name":"SpaceDelete","scope":"SystemOnly"},{"name":"AdministerSystem","scope":"SystemOnly"},{"name":"InterruptionSubmitOverride","scope":"SpaceOnly"}],"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/permissions/me", null, """200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID] {"data":{"userId":4,"permissions":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }
}
