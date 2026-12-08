using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Xunit;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: the <c>Idempotency-Key</c> header over HTTP through the real API host (JWT and API-key authentication, MVC filters, the
/// Mediator pipe with space membership, authorization, unit of work, validation and idempotency) on a TestServer over a real, isolated
/// Postgres database, by a caller holding a real built-in role. A retried create runs once and answers the same body again, marked replayed;
/// the same key with a different body is refused (422), a malformed key is refused (400), a key still in progress answers 409 with
/// <c>Retry-After</c>; a call without the header answers exactly as before and records nothing.
/// </summary>
[Trait("Category", "E2E")]
public class IdempotencyKeyE2ETests : IClassFixture<ApiHostE2EFixture<IdempotencyKeyE2ETests>>, IAsyncLifetime
{
    private const string Canonical = "/api/v2/environments";
    private const string Legacy = "/api/environments/create";

    private readonly ApiHostE2EFixture<IdempotencyKeyE2ETests> _fixture;

    private RoutingCaller _owner;

    public IdempotencyKeyE2ETests(ApiHostE2EFixture<IdempotencyKeyE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt, Canonical)]
    [InlineData(Credential.ApiKey, Canonical)]
    [InlineData(Credential.Jwt, Legacy)]
    [InlineData(Credential.ApiKey, Legacy)]
    public async Task RetryWithTheSameKey_CreatesOnce_AndAnswersTheSameBodyAgain_MarkedReplayed(Credential credential, string path)
    {
        var key = NewKey();
        var body = Environment("retried");

        var first = await SendAsync(credential, path, body, key);
        var second = await SendAsync(credential, path, body, key);

        first.Status.ShouldBe(path == Canonical ? HttpStatusCode.Created : HttpStatusCode.OK, first.Raw);
        second.Status.ShouldBe(first.Status);
        second.Raw.ShouldBe(first.Raw);
        second.Header("Location").ShouldBe(first.Header("Location"));
        first.Header("Idempotent-Replayed").ShouldBeNull();
        second.Header("Idempotent-Replayed").ShouldBe("true");
        (await EnvironmentsNamedAsync(body.name)).ShouldBe(1);
    }

    [Theory]
    [InlineData(Credential.Jwt, Canonical, HttpStatusCode.UnprocessableEntity)]
    [InlineData(Credential.ApiKey, Legacy, HttpStatusCode.OK)]
    public async Task SameKey_WithADifferentBody_IsRefused_AndCreatesNothing(Credential credential, string path, HttpStatusCode status)
    {
        var key = NewKey();
        var other = Environment("other");

        await SendAsync(credential, path, Environment("original"), key);
        var refused = await SendAsync(credential, path, other, key);

        refused.Status.ShouldBe(status, refused.Raw);
        refused.Code.ShouldBe(422);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("IdempotencyKeyReused");
        (await EnvironmentsNamedAsync(other.name)).ShouldBe(0);
    }

    [Theory]
    [InlineData(Credential.Jwt, Canonical, HttpStatusCode.BadRequest)]
    [InlineData(Credential.ApiKey, Legacy, HttpStatusCode.OK)]
    public async Task MalformedKey_IsRefused_AndCreatesNothing(Credential credential, string path, HttpStatusCode status)
    {
        var body = Environment("malformed");

        var refused = await SendAsync(credential, path, body, "has spaces");

        refused.Status.ShouldBe(status, refused.Raw);
        refused.Code.ShouldBe(400);
        refused.Body!["errorKind"]!.GetValue<string>().ShouldBe("IdempotencyKeyInvalid");
        (await EnvironmentsNamedAsync(body.name)).ShouldBe(0);
    }

    [Fact]
    public async Task KeyStillInProgress_Answers409_WithRetryAfter()
    {
        var key = NewKey();
        var body = Environment("in-flight");

        await SendAsync(Credential.Jwt, Canonical, body, key);
        await _fixture.Run<SquidDbContext>(db => db.Database.ExecuteSqlInterpolatedAsync($"UPDATE idempotency_record SET status = 1, locked_until = now() + interval '5 minutes' WHERE idempotency_key = {key}"));

        var busy = await SendAsync(Credential.Jwt, Canonical, body, key);

        busy.Status.ShouldBe(HttpStatusCode.Conflict, busy.Raw);
        busy.Body!["errorKind"]!.GetValue<string>().ShouldBe("IdempotentRequestInFlight");
        busy.Header("Retry-After").ShouldBe("1");
    }

    [Theory]
    [InlineData(Credential.Jwt, Canonical)]
    [InlineData(Credential.ApiKey, Legacy)]
    public async Task WithoutTheHeader_EveryCallCreates_NothingIsRecorded_AndNoReplayHeaderIsSent(Credential credential, string path)
    {
        var body = Environment("plain");
        var records = await RecordCountAsync();

        var first = await SendAsync(credential, path, body, key: null);
        var second = await SendAsync(credential, path, body with { slug = body.slug + "-2" }, key: null);

        first.Code.ShouldBe(path == Canonical ? 201 : 200, first.Raw);
        second.Code.ShouldBe(first.Code, second.Raw);
        first.Header("Idempotent-Replayed").ShouldBeNull();
        second.Header("Idempotent-Replayed").ShouldBeNull();
        (await RecordCountAsync()).ShouldBe(records);
    }

    private static string NewKey() => $"e2e-{Guid.NewGuid():N}";

    private static EnvironmentBody Environment(string name) => new(1, $"{name}-{Guid.NewGuid():N}", $"{name}-{Guid.NewGuid():N}", 1);

    private Task<int> EnvironmentsNamedAsync(string name) => _fixture.Run<SquidDbContext, int>(db => db.Set<DeploymentEnvironment>().CountAsync(e => e.Name == name));

    private Task<int> RecordCountAsync() => _fixture.Run<SquidDbContext, int>(db => db.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM idempotency_record").SingleAsync());

    private async Task<RoutingAnswer> SendAsync(Credential credential, string path, EnvironmentBody body, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };

        if (credential == Credential.Jwt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _owner.Jwt);
        else request.Headers.Add("X-API-KEY", _owner.ApiKey);

        request.Headers.Add("X-Space-Id", "1");

        if (key != null) request.Headers.TryAddWithoutValidation("Idempotency-Key", key);

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new RoutingAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    // Serialized as the SPA sends it: camelCase property names.
    private sealed record EnvironmentBody(int spaceId, string name, string slug, int sortOrder);
}
