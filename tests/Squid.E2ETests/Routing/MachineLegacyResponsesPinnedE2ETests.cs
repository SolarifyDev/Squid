using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: every legacy route of MachineController that gains a canonical successor, over HTTP through the real API host on a fresh,
/// isolated Postgres database — successes, missing ids, a permission denial — compared with what the unmodified controller on main answered
/// to the same script (captured once and pinned here). Only the deprecation headers a migration adds, the per-request <c>X-Correlation-ID</c>
/// value and write-time timestamps may differ. The routes field agents and install scripts call are not migrated and not replayed here.
/// </summary>
[Trait("Category", "E2E")]
public class MachineLegacyResponsesPinnedE2ETests : IClassFixture<ApiHostE2EFixture<MachineLegacyResponsesPinnedE2ETests>>
{
    private const string Ok = "200 [Content-Type: application/json; charset=utf-8 | X-Correlation-ID]";

    private readonly ApiHostE2EFixture<MachineLegacyResponsesPinnedE2ETests> _fixture;

    public MachineLegacyResponsesPinnedE2ETests(ApiHostE2EFixture<MachineLegacyResponsesPinnedE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task LegacyRoutes_AnswerExactlyWhatMainAnswered()
    {
        var owner = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.SpaceOwner, 1);
        var viewer = await RoutingTestUsers.CreateWithRoleAsync(_fixture, BuiltInRoles.ProjectViewer, 1);
        var machineId = await SeedMachineAsync();

        await LegacyResponsePins.AssertAsync(_fixture.Client, owner, 1, OwnerScript(machineId));
        await LegacyResponsePins.AssertAsync(_fixture.Client, viewer, 1, ViewerScript(machineId));
    }

    private static IEnumerable<LegacyPin> OwnerScript(int machineId)
    {
        yield return new LegacyPin("GET", "/api/machines/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"machines":[{"id":1,"name":"pinned-machine","isDisabled":false,"roles":["web"],"environmentIds":[],"machinePolicyId":null,"endpoint":"{\"Thumbprint\": \"PINNED-THUMBPRINT\", \"SubscriptionId\": \"pinned-sub\", \"CommunicationStyle\": \"TentaclePolling\"}","spaceId":1,"slug":"pinned-machine","healthStatus":0,"healthLastChecked":null,"healthDetail":null,"agentVersion":""}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/update", $"{{\"machineId\":{machineId},\"name\":\"pinned-renamed\",\"isDisabled\":true}}", Ok + """ {"data":{"id":1,"name":"pinned-renamed","isDisabled":true,"roles":["web"],"environmentIds":[],"machinePolicyId":null,"endpoint":"{\"Thumbprint\": \"PINNED-THUMBPRINT\", \"SubscriptionId\": \"pinned-sub\", \"CommunicationStyle\": \"TentaclePolling\"}","spaceId":1,"slug":"pinned-machine","healthStatus":0,"healthLastChecked":null,"healthDetail":null,"agentVersion":""},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/update", "{\"machineId\":987654,\"name\":\"missing\"}", Ok + """ {"msg":"Machine with id 987654 not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", $"/api/machines/{machineId}/health-check", null, Ok + """ {"data":{"successful":false,"detail":"Machine 'pinned-renamed' is disabled — enable it before running a health check.","cause":null,"errorCode":"machine_disabled","agentVersion":"","os":"","checkedAt":"<timestamp>"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/987654/health-check", null, Ok + """ {"data":{"successful":false,"detail":"Machine 987654 not found","cause":null,"errorCode":"machine_not_found","agentVersion":"","os":"","checkedAt":"<timestamp>"},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/987654/test-connection", null, Ok + """ {"msg":"Machine with id 987654 not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/987654/test-connection/draft", "{\"clusterUrl\":\"https://127.0.0.1:1\"}", Ok + """ {"msg":"Machine with id 987654 not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/test-connection/kubernetes-api", "{\"spaceId\":1,\"clusterUrl\":\"\"}", Ok + """ {"msg":"Validation failed: \n -- ClusterUrl: Enter the cluster's API server URL, for example https://my-cluster.example.com:6443. Severity: Error\n -- ResourceReferences: Choose an account or a client certificate, or use the service account of the pod Squid runs in. Severity: Error","code":400,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":[{"field":"ClusterUrl","message":"Enter the cluster's API server URL, for example https://my-cluster.example.com:6443."},{"field":"ResourceReferences","message":"Choose an account or a client certificate, or use the service account of the pod Squid runs in."}]}""");
        yield return new LegacyPin("POST", "/api/machines/987654/upgrade", "{}", Ok + """ {"msg":"Machine with id 987654 not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/machines/987654/upgrade-info", null, Ok + """ {"msg":"Machine with id 987654 not found","code":404,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/machines/{machineId}/upgrade-events", null, Ok + """ {"data":{"machineId":1,"events":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/machines/{machineId}/upgrade-log", null, Ok + """ {"data":{"machineId":1,"log":""},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/machines/{machineId}/upgrade-status", null, Ok + """ {"data":{"machineId":1,"status":null},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", $"/api/machines/{machineId}/connection-log?maxEntries=5", null, Ok + """ {"data":{"machineId":1,"endpoint":"poll://pinned-sub/","entries":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/machines/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":1,"machines":[{"id":1,"name":"pinned-renamed","isDisabled":true,"roles":["web"],"environmentIds":[],"machinePolicyId":null,"endpoint":"{\"Thumbprint\": \"PINNED-THUMBPRINT\", \"SubscriptionId\": \"pinned-sub\", \"CommunicationStyle\": \"TentaclePolling\"}","spaceId":1,"slug":"pinned-machine","healthStatus":0,"healthLastChecked":null,"healthDetail":null,"agentVersion":""}]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/delete", $"{{\"ids\":[{machineId},987654]}}", Ok + """ {"data":{"failIds":[987654]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("GET", "/api/machines/list?pageIndex=1&pageSize=10", null, Ok + """ {"data":{"count":0,"machines":[]},"msg":"Success","code":200,"missingPermission":null,"suggestedRoles":null,"errorKind":null,"fieldErrors":null}""");
    }

    private static IEnumerable<LegacyPin> ViewerScript(int machineId)
    {
        yield return new LegacyPin("POST", "/api/machines/update", $"{{\"machineId\":{machineId},\"name\":\"denied\"}}", Ok + """ {"msg":"Permission denied: MachineEdit. Permission MachineEdit not granted to user Missing permission 'MachineEdit'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineEdit' to their existing role.","code":403,"missingPermission":"MachineEdit","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
        yield return new LegacyPin("POST", "/api/machines/delete", "{\"ids\":[987654]}", Ok + """ {"msg":"Permission denied: MachineDelete. Permission MachineDelete not granted to user Missing permission 'MachineDelete'. Built-in roles that grant it: Space Owner, Environment Manager. Assign one of these roles to the API key user, or add 'MachineDelete' to their existing role.","code":403,"missingPermission":"MachineDelete","suggestedRoles":["Space Owner","Environment Manager"],"errorKind":null,"fieldErrors":null}""");
    }

    private async Task<int> SeedMachineAsync()
    {
        var machine = new Machine { Name = "pinned-machine", Slug = "pinned-machine", Roles = "[\"web\"]", EnvironmentIds = "[]", SpaceId = 1, Endpoint = """{"CommunicationStyle":"TentaclePolling","SubscriptionId":"pinned-sub","Thumbprint":"PINNED-THUMBPRINT"}""" };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return machine.Id;
    }
}
