using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the legacy registration and install-script routes of MachineController (the ones agents and install scripts in the field
/// call), over HTTP through the real API host on a fresh, isolated Postgres database — registrations and permission denials — compared with
/// what the unmodified controller on main answered to the same script (captured once and pinned here). The registrations gain canonical twins
/// but no successor and the install scripts no canonical route, so not even the deprecation headers may differ (MachineCanonicalRoutesE2ETests
/// pins their absence). Left out: validation failures (FluentValidation's default messages follow the host's culture), a Tentacle
/// registration (it answers the server certificate's thumbprint, which differs per host) and a successful install script (it holds a
/// bootstrap key); MachineConnectionCanonicalRoutesE2ETests compares the registrations with their canonical twins instead.
/// </summary>
[Trait("Category", "E2E")]
public class MachineConnectionLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<MachineConnectionLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<MachineConnectionLegacyResponsesPinnedE2ETests> _fixture;

    public MachineConnectionLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<MachineConnectionLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript());
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript());
    }

    private static IEnumerable<LegacyPin> OwnerScript()
    {
        yield return new LegacyPin("POST", "/api/machines/register/ssh", "{\"spaceId\":1,\"machineName\":\"pinned-ssh\",\"host\":\"10.0.0.2\"}", Ok + """ {"data":{"machineId":1,"serverThumbprint":null,"subscriptionUri":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/register/openclaw", "{\"spaceId\":1,\"machineName\":\"pinned-openclaw\"}", Ok + """ {"data":{"machineId":2,"serverThumbprint":null,"subscriptionUri":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript()
    {
        yield return new LegacyPin("POST", "/api/machines/register/kubernetes-agent", "{\"spaceId\":1,\"machineName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/register/kubernetes-api", "{\"spaceId\":1,\"machineName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/register/openclaw", "{\"spaceId\":1,\"machineName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/register/ssh", "{\"spaceId\":1,\"machineName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/register/tentacle-polling", "{\"spaceId\":1,\"machineName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/register/tentacle-listening", "{\"spaceId\":1,\"machineName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/generate-tentacle-install-script", "{\"spaceId\":1,\"machineName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/generate-kubernetes-agent-install-script", "{\"spaceId\":1,\"agentName\":\"denied\"}", Ok + """ {"msg":"Permission denied: MachineCreate. Permission MachineCreate not granted to user Missing permission 'MachineCreate'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineCreate' to their existing role.","code":403,"missingPermission":"MachineCreate","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
    }
}
