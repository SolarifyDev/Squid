using Shouldly;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Squid.Api.Mcp;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Models.Assistant;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.Assistant;

/// <summary>
/// High fidelity: the assistant's one write through <see cref="Squid.Api.Assistant.IAssistantToolExecutor"/> on the production API host over a real Postgres, with a run id. It previews the deployment of an
/// existing release; applying it is refused with ConfirmationRequired and leaves a pending approval that says the assistant and the run asked; the person signed in approves it over HTTP; applying
/// again deploys exactly once. In a protected environment, and for any operation but a deployment, the apply is refused and no approval is asked for.
/// </summary>
[Trait("Category", "AssistantE2E")]
public class AssistantWriteGatingE2ETests : IClassFixture<ApiHostE2EFixture<AssistantWriteGatingE2ETests>>, IAsyncLifetime
{
    private readonly ApiHostE2EFixture<AssistantWriteGatingE2ETests> _fixture;

    private RoutingCaller _person;
    private int _personId;

    public AssistantWriteGatingE2ETests(ApiHostE2EFixture<AssistantWriteGatingE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _personId = UserIdOf(_person);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ADeployment_NeedsAPersonsApproval_ThenDeploysExactlyOnce()
    {
        var (world, releaseId) = await WorldAsync();
        var run = Guid.NewGuid();
        var preview = await ExecuteAsync(McpTools.PlanDeploy, new { releaseId, environmentId = world.EnvironmentId }, run);
        var applyWith = StructuredOf(preview)["applyWith"]!;

        var refused = await ExecuteAsync(McpTools.ApplyPlan, applyWith, run);

        preview.IsError.ShouldBeFalse(preview.Text);
        StructuredOf(preview)["data"]!["assistantRefusals"]!.AsArray().ShouldBeEmpty();
        StructuredOf(preview)["data"]!["requiresConfirmation"]!.GetValue<bool>().ShouldBeTrue();
        refused.IsError.ShouldBeTrue(refused.Text);
        StructuredOf(refused)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        StructuredOf(refused)["nextStep"]!.GetValue<string>().ShouldContain("waits for their approval", Case.Insensitive);
        (await DeploymentsAsync(releaseId, world.EnvironmentId)).ShouldBe("0");

        var planId = (await ScalarAsync(_fixture, $"SELECT plan_id FROM plan_approval WHERE run_id = '{run}'"))!;
        var pending = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/plans/approvals/pending?spaceId=1");
        var mine = pending.Data!["items"]!.AsArray().Single(i => i!["planId"]!.GetValue<string>() == planId)!;
        (mine["requester"]!["label"]!.GetValue<string>(), mine["runId"]!.GetValue<string>()).ShouldBe(("Squid assistant", run.ToString()));

        var approved = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/plans/{planId}/approve", new { });
        var applied = await ExecuteAsync(McpTools.ApplyPlan, applyWith, run);
        var again = await ExecuteAsync(McpTools.ApplyPlan, applyWith, run);

        approved.Status.ShouldBe(HttpStatusCode.OK, approved.Raw);
        applied.IsError.ShouldBeFalse(applied.Text);
        again.IsError.ShouldBeFalse(again.Text);
        (await DeploymentsAsync(releaseId, world.EnvironmentId)).ShouldBe("1", "the approval deploys once, and applying the same plan again replays");
    }

    [Fact]
    public async Task ADeployment_ToAProtectedEnvironment_IsRefused_NothingIsAsked_AndThePreviewSaysTheAssistantCannotApplyIt()
    {
        var (world, releaseId) = await WorldAsync();
        await _fixture.Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync($"UPDATE environment SET is_protected = true WHERE id = {world.EnvironmentId}"));
        var run = Guid.NewGuid();
        var preview = await ExecuteAsync(McpTools.PlanDeploy, new { releaseId, environmentId = world.EnvironmentId }, run);

        var refused = await ExecuteAsync(McpTools.ApplyPlan, StructuredOf(preview)["applyWith"]!, run);

        StructuredOf(preview)["data"]!["assistantRefusals"]!.AsArray().Select(r => r!["code"]!.GetValue<string>()).ShouldBe(["AssistantProtectedEnvironment"]);
        refused.IsError.ShouldBeTrue(refused.Text);
        StructuredOf(refused)["errorKind"]!.GetValue<string>().ShouldBe("AssistantProtectedEnvironment");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM plan_approval WHERE run_id = '{run}'")).ShouldBe("0");
        (await DeploymentsAsync(releaseId, world.EnvironmentId)).ShouldBe("0");
    }

    // A script of the deployment runs on a machine in every environment the machine is in: Development's deployment reaches a protected Production through a shared machine.
    [Fact]
    public async Task ADeployment_ToAnUnprotectedEnvironment_WhoseMachineIsAlsoInAProtectedOne_IsRefused_NothingIsAsked_AndThePreviewSaysSo()
    {
        var (world, releaseId, production) = await SharedMachineReleaseWorldAsync(_fixture);
        await _fixture.Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync($"UPDATE environment SET is_protected = true WHERE id = {production}"));
        var run = Guid.NewGuid();
        var preview = await ExecuteAsync(McpTools.PlanDeploy, new { releaseId, environmentId = world.EnvironmentId }, run);

        var refused = await ExecuteAsync(McpTools.ApplyPlan, StructuredOf(preview)["applyWith"]!, run);

        preview.IsError.ShouldBeFalse(preview.Text);
        StructuredOf(preview)["data"]!["assistantRefusals"]!.AsArray().Select(r => r!["code"]!.GetValue<string>()).ShouldBe(["AssistantProtectedEnvironment"]);
        refused.IsError.ShouldBeTrue(refused.Text);
        StructuredOf(refused)["errorKind"]!.GetValue<string>().ShouldBe("AssistantProtectedEnvironment");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM plan_approval WHERE run_id = '{run}'")).ShouldBe("0");
        (await DeploymentsAsync(releaseId, world.EnvironmentId)).ShouldBe("0");
    }

    [Fact]
    public async Task TheSameDeployment_WithNoProtectedEnvironmentAmongItsMachinesEnvironments_StillWaitsForAPerson()
    {
        var (world, releaseId, _) = await SharedMachineReleaseWorldAsync(_fixture);
        var run = Guid.NewGuid();
        var preview = await ExecuteAsync(McpTools.PlanDeploy, new { releaseId, environmentId = world.EnvironmentId }, run);

        var refused = await ExecuteAsync(McpTools.ApplyPlan, StructuredOf(preview)["applyWith"]!, run);

        StructuredOf(preview)["data"]!["assistantRefusals"]!.AsArray().ShouldBeEmpty();
        StructuredOf(refused)["errorKind"]!.GetValue<string>().ShouldBe("ConfirmationRequired");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM plan_approval WHERE run_id = '{run}'")).ShouldBe("1");
    }

    // What the person is asked to approve names the values the assistant chose, so a value the model was talked into cannot be approved unseen.
    [Fact]
    public async Task TheApproval_NamesEveryPromptedValueTheAssistantGave_AndASensitiveOneOnlyBySetting()
    {
        var (world, releaseId) = await WorldAsync();
        var run = Guid.NewGuid();
        var preview = await ExecuteAsync(McpTools.PlanDeploy, new { releaseId, environmentId = world.EnvironmentId, formValues = new Dictionary<string, string> { ["Region"] = "eu-west", ["Script"] = new string('x', 300) } }, run);

        await ExecuteAsync(McpTools.ApplyPlan, StructuredOf(preview)["applyWith"]!, run);

        var confirmation = JsonNode.Parse((await ScalarAsync(_fixture, $"SELECT confirmation_json::text FROM plan_approval WHERE run_id = '{run}'"))!)!;
        var details = confirmation["operations"]![0]!["details"]!.AsArray().Select(d => d!.GetValue<string>()).ToList();

        details[0].ShouldStartWith("Deploy release 1.0.0 of project");
        details[1].ShouldBe($"Prompted value \"Region\" = \"eu-west\"");
        details[2].ShouldBe($"Prompted value \"Script\" = \"{new string('x', 120)}…\" (cut: the full value is 300 characters)");
    }

    [Fact]
    public async Task AnyOtherOperation_CanBePreviewedButNotApplied_AndNothingIsAsked()
    {
        var run = Guid.NewGuid();
        var name = $"asst-created-{Guid.NewGuid():N}";
        var operations = new[] { new { @ref = "create", operationId = "Environment_CreateEnvironment", body = new { name, slug = name } } };
        var preview = await ExecuteAsync(McpTools.PreviewPlan, new { operations }, run);

        var refused = await ExecuteAsync(McpTools.ApplyPlan, StructuredOf(preview)["applyWith"]!, run);

        preview.IsError.ShouldBeFalse(preview.Text);
        StructuredOf(preview)["data"]!["assistantRefusals"]!.AsArray().Select(r => r!["code"]!.GetValue<string>()).ShouldBe(["AssistantOperationNotAllowed"]);
        refused.IsError.ShouldBeTrue(refused.Text);
        StructuredOf(refused)["errorKind"]!.GetValue<string>().ShouldBe("AssistantOperationNotAllowed");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM plan_approval WHERE run_id = '{run}'")).ShouldBe("0");
        (await ScalarAsync(_fixture, $"SELECT count(*) FROM environment WHERE name = '{name}'")).ShouldBe("0");
    }

    private Task<AssistantToolResult> ExecuteAsync(string tool, object arguments, Guid run) => ExecutorOf(_fixture).ExecuteAsync(Call(_personId, 1, tool, arguments) with { RunId = run }, CancellationToken.None);

    private Task<string> DeploymentsAsync(int releaseId, int environmentId) => ScalarAsync(_fixture, $"SELECT count(*) FROM deployment WHERE release_id = {releaseId} AND environment_id = {environmentId}");

    private Task<(DeliveryWorld World, int ReleaseId)> WorldAsync() => ReleaseWorldAsync(_fixture);
}
