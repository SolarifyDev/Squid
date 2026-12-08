using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.Deployments;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: the production API host (JWT and API-key authentication with the real Redis cache, canonical and legacy routes, MVC filters, the
/// Mediator pipeline with space membership, authorization, validation, the AI-agent gate and idempotency) on a TestServer over a real, isolated
/// Postgres database. A Space Owner holds a JWT, a User key, a Bootstrap key and an AiAgent key created through
/// <c>POST api/v2/users/me/api-keys</c>; manual interventions are raised on the task a real deployment queued. Proves an AI agent can neither
/// answer an interruption (no self-approval of a guided failure or manual intervention) nor change an environment's protection, on canonical and
/// legacy routes, that nothing changes and no idempotency key is held when it is refused, and that the person's other credentials, CI's keys
/// included, act exactly as before.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class HumanOnlyOperationsE2ETests : IClassFixture<ApiHostE2EFixture<HumanOnlyOperationsE2ETests>>, IAsyncLifetime
{
    private const int SpaceId = 1;

    private readonly ApiHostE2EFixture<HumanOnlyOperationsE2ETests> _fixture;

    private DeliveryCaller _owner;
    private string _agentKey;
    private string _bootstrapKey;
    private int _taskId;
    private int _deploymentId;

    public HumanOnlyOperationsE2ETests(ApiHostE2EFixture<HumanOnlyOperationsE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public enum Caller
    {
        Jwt,
        UserKey,
        BootstrapKey,
        AiAgentKey
    }

    public async Task InitializeAsync()
    {
        _owner = await DeliverySeed.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, SpaceId);
        _agentKey = await CreateKeyAsync(ApiKeyKind.AiAgent);
        _bootstrapKey = await CreateBootstrapKeyAsync();

        var world = await DeliverySeed.CreateAsync(_fixture, $"human-only-{Guid.NewGuid():N}");
        var release = await SendAsync(Caller.Jwt, HttpMethod.Post, "/api/v2/releases", new { version = "1.0.0", projectId = world.ProjectId, channelId = world.ChannelId });
        var deployment = await SendAsync(Caller.Jwt, HttpMethod.Post, "/api/v2/deployments", new { releaseId = release.Data!["id"]!.GetValue<int>(), environmentId = world.EnvironmentId });

        _taskId = deployment.Data!["taskId"]!.GetValue<int>();
        _deploymentId = deployment.Data!["deployment"]!["id"]!.GetValue<int>();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("POST", "/api/v2/interruptions/{0}/submission", true)]
    [InlineData("POST", "/api/interruptions/{0}/submit", false)]
    [InlineData("POST", "/api/v2/interruptions/{0}/responsibility", true)]
    [InlineData("PUT", "/api/interruptions/{0}/responsible", false)]
    public async Task AiAgent_CannotAnswerOrTakeAnInterruption_AndItStaysPending(string method, string template, bool canonical)
    {
        var id = await RaiseAsync();

        var refused = await SendAsync(Caller.AiAgentKey, new HttpMethod(method), string.Format(template, id), new { interruptionId = id, userId = "agent", values = new Dictionary<string, string> { ["Result"] = "Proceed" } });

        AssertRefused(refused, canonical);
        (await StoredAsync(id)).ShouldBe((false, null), "the interruption must be untouched");
    }

    [Fact]
    public async Task AiAgent_CannotChangeAnEnvironmentsProtection_AndItStaysAsItWas()
    {
        var id = await CreateEnvironmentAsync();

        var refused = await SendAsync(Caller.AiAgentKey, HttpMethod.Put, $"/api/v2/environments/{id}/protection", new { isProtected = true });

        AssertRefused(refused, canonical: true);
        (await IsProtectedAsync(id)).ShouldBeFalse();
    }

    [Fact]
    public async Task AiAgent_RefusedWithAnIdempotencyKey_HoldsNoKey()
    {
        var id = await RaiseAsync();
        var key = $"agent-submit-{Guid.NewGuid():N}";

        var refused = await SendAsync(Caller.AiAgentKey, HttpMethod.Post, $"/api/v2/interruptions/{id}/submission", new { values = new Dictionary<string, string> { ["Result"] = "Proceed" } }, key);

        AssertRefused(refused, canonical: true);
        (await RecordsWithKeyAsync(key)).ShouldBe(0);
    }

    [Fact]
    public async Task AiAgent_StillReadsInterruptions()
    {
        var id = await RaiseAsync();

        var listed = await SendAsync(Caller.AiAgentKey, HttpMethod.Get, $"/api/v2/tasks/{_taskId}/interruptions?take=100");

        listed.Status.ShouldBe(HttpStatusCode.OK, listed.Raw);
        listed.Data!["items"]!.AsArray().Select(n => n!["id"]!.GetValue<int>()).ShouldContain(id);
    }

    [Theory]
    [InlineData(Caller.Jwt)]
    [InlineData(Caller.UserKey)]
    [InlineData(Caller.BootstrapKey)]
    public async Task OtherCallers_AnswerInterruptions_AsBefore(Caller caller)
    {
        var id = await RaiseAsync();

        var answered = await SendAsync(caller, HttpMethod.Post, $"/api/v2/interruptions/{id}/submission", new { values = new Dictionary<string, string> { ["Result"] = "Abort" } });

        answered.Status.ShouldBe(HttpStatusCode.OK, answered.Raw);
        answered.Body!["errorKind"].ShouldBeNull();
        (await StoredAsync(id)).Resolved.ShouldBeTrue();
    }

    [Theory]
    [InlineData(Caller.Jwt)]
    [InlineData(Caller.UserKey)]
    public async Task OtherCallers_ChangeProtection_AsBefore(Caller caller)
    {
        var id = await CreateEnvironmentAsync();

        var changed = await SendAsync(caller, HttpMethod.Put, $"/api/v2/environments/{id}/protection", new { isProtected = true });

        changed.Status.ShouldBe(HttpStatusCode.OK, changed.Raw);
        (await IsProtectedAsync(id)).ShouldBeTrue();
    }

    private static void AssertRefused(RoutingAnswer refused, bool canonical)
    {
        refused.Status.ShouldBe(canonical ? HttpStatusCode.Forbidden : HttpStatusCode.OK, refused.Raw);
        refused.Code.ShouldBe(403, refused.Raw);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("HumanOnlyOperation");
        refused.Body!["msg"]!.GetValue<string>().ShouldBe("This operation must be performed by a person; AI agents cannot perform it");
        refused.Body!["missingPermission"].ShouldBeNull();
    }

    private async Task<RoutingAnswer> SendAsync(Caller caller, HttpMethod method, string path, object body = null, string idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path);

        Authenticate(request, caller);
        request.Headers.Add("X-Space-Id", SpaceId.ToString());

        if (idempotencyKey != null) request.Headers.Add("Idempotency-Key", idempotencyKey);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private void Authenticate(HttpRequestMessage request, Caller caller)
    {
        if (caller == Caller.Jwt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _owner.Jwt);
        else request.Headers.Add("X-API-KEY", caller switch { Caller.UserKey => _owner.ApiKey, Caller.BootstrapKey => _bootstrapKey, _ => _agentKey });
    }

    private async Task<string> CreateKeyAsync(ApiKeyKind kind)
    {
        var created = await SendAsync(Caller.Jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose = $"human-only e2e {Guid.NewGuid():N}", kind = (int)kind });

        created.Status.ShouldBe(HttpStatusCode.OK, created.Raw);

        return created.Data!["apiKey"]!.GetValue<string>();
    }

    /// <summary>The kind is what makes a key a bootstrap key; a User key of the owner is re-kinded so it keeps the owner's permissions.</summary>
    private async Task<string> CreateBootstrapKeyAsync()
    {
        var raw = await CreateKeyAsync(ApiKeyKind.User);

        await _fixture.Run<IRepository>(r => r.ExecuteUpdateAsync<UserAccountApiKey>(k => k.ApiKey == raw, s => s.SetProperty(k => k.Kind, ApiKeyKind.Bootstrap)));

        return raw;
    }

    private async Task<int> CreateEnvironmentAsync()
    {
        var created = await SendAsync(Caller.Jwt, HttpMethod.Post, "/api/v2/environments", new { spaceId = SpaceId, name = $"human-only-{Guid.NewGuid():N}", slug = $"human-only-{Guid.NewGuid():N}", sortOrder = 1 });

        return created.Data!["environment"]!["id"]!.GetValue<int>();
    }

    private async Task<bool> IsProtectedAsync(int environmentId)
    {
        var read = await SendAsync(Caller.Jwt, HttpMethod.Get, $"/api/v2/environments/{environmentId}");

        return read.Data!["isProtected"]!.GetValue<bool>();
    }

    private async Task<int> RaiseAsync()
    {
        var interruption = new DeploymentInterruption { ServerTaskId = _taskId, DeploymentId = _deploymentId, InterruptionType = InterruptionType.ManualIntervention, StepName = "step", ActionName = $"action-{Guid.NewGuid():N}", MachineName = string.Empty, SpaceId = SpaceId };

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(interruption).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return interruption.Id;
    }

    private Task<(bool Resolved, string ResponsibleUserId)> StoredAsync(int id) => _fixture.Run<IRepository, (bool, string)>(async r =>
    {
        var stored = await r.QueryNoTracking<DeploymentInterruption>(i => i.Id == id).SingleAsync();

        return (stored.ResolvedAt != null, stored.ResponsibleUserId);
    });

    private Task<int> RecordsWithKeyAsync(string key) => _fixture.Run<SquidDbContext, int>(db => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM idempotency_record WHERE idempotency_key = {key}").SingleAsync());
}
