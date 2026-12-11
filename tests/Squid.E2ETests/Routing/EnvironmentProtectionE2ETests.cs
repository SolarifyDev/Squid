using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.Events;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: <c>PUT api/v2/environments/{id}/protection</c> over HTTP through the real API host (JWT and API-key authentication, MVC
/// conventions and filters, the Mediator pipeline with space membership, authorization, role scopes and validation) on a TestServer over a
/// real, isolated Postgres database, with callers holding real built-in roles through teams. Proves protection is toggled only by its own
/// route, shows on every environment read (canonical and legacy), survives the whole-environment update on both routes even when its body
/// names the flag, needs EnvironmentEdit, takes the id from the route, and records each change in the environment's history.
/// </summary>
[Trait("Category", "E2E")]
public class EnvironmentProtectionE2ETests : IClassFixture<ApiHostE2EFixture<EnvironmentProtectionE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/environments";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<EnvironmentProtectionE2ETests> _fixture;

    private RoutingCaller _owner;
    private RoutingCaller _viewer;

    public EnvironmentProtectionE2ETests(ApiHostE2EFixture<EnvironmentProtectionE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _owner = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _viewer = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.ProjectViewer, [], 1);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task Protection_IsToggled_AndShownOnEveryEnvironmentRead(Credential credential)
    {
        var id = await CreateAsync("toggled");

        var protectedAnswer = await ProtectAsync(credential, id, true);

        protectedAnswer.Status.ShouldBe(HttpStatusCode.OK, protectedAnswer.Raw);
        protectedAnswer.Data!["environment"]!["isProtected"]!.GetValue<bool>().ShouldBeTrue();
        (await IsProtectedOnEveryReadAsync(credential, id)).ShouldBe([true, true, true]);

        var cleared = await ProtectAsync(credential, id, false);

        cleared.Status.ShouldBe(HttpStatusCode.OK, cleared.Raw);
        (await IsProtectedOnEveryReadAsync(credential, id)).ShouldBe([false, false, false]);
    }

    [Theory]
    [InlineData(Credential.Jwt, "PUT", Base + "/{0}")]
    [InlineData(Credential.ApiKey, "PUT", Base + "/{0}")]
    [InlineData(Credential.Jwt, "POST", "/api/environments/update")]
    [InlineData(Credential.ApiKey, "POST", "/api/environments/update")]
    public async Task WholeEnvironmentUpdate_KeepsProtection_EvenWhenItsBodyNamesTheFlag(Credential credential, string method, string template)
    {
        var id = await CreateAsync("kept");
        await ProtectAsync(credential, id, true);

        var updated = await _owner.SendAsync(_fixture.Client, credential, new HttpMethod(method), string.Format(template, id), new { id, spaceId = 1, name = $"renamed-{Guid.NewGuid():N}", slug = $"renamed-{Guid.NewGuid():N}", isProtected = false });

        updated.Status.ShouldBe(HttpStatusCode.OK, updated.Raw);
        updated.Code.ShouldBe(200, updated.Raw);
        updated.Data!["environment"]!["isProtected"]!.GetValue<bool>().ShouldBeTrue();
        (await IsProtectedOnEveryReadAsync(credential, id)).ShouldBe([true, true, true]);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task TheRouteIdWins_OverTheBodyId(Credential credential)
    {
        var target = await CreateAsync("target");
        var bystander = await CreateAsync("bystander");

        var answer = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{target}/protection", new { id = bystander, isProtected = true });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
        answer.Data!["environment"]!["id"]!.GetValue<int>().ShouldBe(target);
        (await IsProtectedOnEveryReadAsync(credential, bystander)).ShouldBe([false, false, false]);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task CallerWithoutEnvironmentEdit_IsRefused_AndNothingChanges(Credential credential)
    {
        var id = await CreateAsync("denied");

        var answer = await _viewer.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{id}/protection", new { isProtected = true });

        answer.Status.ShouldBe(HttpStatusCode.Forbidden, answer.Raw);
        answer.Body!["missingPermission"]!.GetValue<string>().ShouldBe("EnvironmentEdit");
        (await IsProtectedOnEveryReadAsync(credential, id)).ShouldBe([false, false, false]);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task MissingEnvironment_IsNotFound(Credential credential)
    {
        var answer = await ProtectAsync(credential, Missing, true);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        answer.Code.ShouldBe(404);
    }

    [Fact]
    public async Task EnvironmentOfAnotherSpace_IsNotFound_AndNotChanged()
    {
        var spaceB = await SpaceIsolation.CreateSpaceAsync(_fixture);
        var ownerOfB = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], spaceB);
        var id = await CreateAsync("space-one");

        var answer = await ownerOfB.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{id}/protection", new { isProtected = true }, spaceB);

        answer.Status.ShouldBe(HttpStatusCode.NotFound, answer.Raw);
        (await IsProtectedOnEveryReadAsync(Credential.Jwt, id)).ShouldBe([false, false, false]);
    }

    [Fact]
    public async Task EachChange_IsInTheEnvironmentsHistory_WithTheOldAndNewValue()
    {
        var id = await CreateAsync("history");

        await ProtectAsync(Credential.Jwt, id, true);
        await ProtectAsync(Credential.Jwt, id, true);
        await ProtectAsync(Credential.ApiKey, id, false);

        var history = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/events?environmentId={id}&documentType=Environment&take=100");
        var changes = history.Data!["items"]!.AsArray().Where(e => e!["category"]!.GetValue<int>() == (int)EventCategory.EnvironmentProtectionChanged).Reverse().ToList();

        history.Status.ShouldBe(HttpStatusCode.OK, history.Raw);
        changes.Select(ChangeOf).ShouldBe([("false", "true"), ("true", "false")]);
        changes.ShouldAllBe(e => e!["categoryName"]!.GetValue<string>() == "Environment protection changed");
    }

    private Task<RoutingAnswer> ProtectAsync(Credential credential, int id, bool isProtected) => _owner.SendAsync(_fixture.Client, credential, HttpMethod.Put, $"{Base}/{id}/protection", new { isProtected });

    private async Task<bool[]> IsProtectedOnEveryReadAsync(Credential credential, int id)
    {
        var single = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}/{id}");
        var page = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take=500");
        var legacy = await _owner.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/environments/list?pageIndex=1&pageSize=500");

        return [Flag(single.Data), Flag(Find(page.Data!["items"], id)), Flag(Find(legacy.Data!["environments"], id))];
    }

    private static JsonNode Find(JsonNode list, int id) => list!.AsArray().Single(e => e!["id"]!.GetValue<int>() == id);

    private static bool Flag(JsonNode environment) => environment!["isProtected"]!.GetValue<bool>();

    private static (string Old, string New) ChangeOf(JsonNode @event)
    {
        var change = JsonNode.Parse(@event!["referencesJson"]!.GetValue<string>())!["Changes"]!.AsArray().Single()!;

        change["Field"]!.GetValue<string>().ShouldBe("IsProtected");

        return (change["OldValue"]!.GetValue<string>(), change["NewValue"]!.GetValue<string>());
    }

    private async Task<int> CreateAsync(string name)
    {
        var created = await _owner.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, Base, new { spaceId = 1, name = $"{name}-{Guid.NewGuid():N}", slug = $"{name}-{Guid.NewGuid():N}", sortOrder = 1 });

        return created.Data!["environment"]!["id"]!.GetValue<int>();
    }
}
