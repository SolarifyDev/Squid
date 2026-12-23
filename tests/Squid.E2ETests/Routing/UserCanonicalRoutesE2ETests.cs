using System.Net;
using System.Net.Http;
using Shouldly;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Requests;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>
/// High fidelity: UserController's canonical routes — the user list, the caller's own account and permissions, passwords and user status —
/// and the legacy AccountController, UserController and PermissionController routes they succeed, over HTTP through the real API host (JWT and
/// API-key authentication, MVC conventions and filters, the Mediator pipeline with authorization and validation) on a TestServer over a real,
/// isolated Postgres database, with an administrator holding the built-in System Administrator role and a person holding none. Users are not
/// space or role-scope resources, so there is no space isolation or scoped list to prove; a conflict is not an outcome any of these routes has.
/// </summary>
[Trait("Category", "E2E")]
public class UserCanonicalRoutesE2ETests : IClassFixture<ApiHostE2EFixture<UserCanonicalRoutesE2ETests>>, IAsyncLifetime
{
    private const string Base = "/api/v2/users";
    private const int Missing = 987654;

    private readonly ApiHostE2EFixture<UserCanonicalRoutesE2ETests> _fixture;

    private RoutingCaller _admin;
    private RoutingCaller _person;
    private string _personName;
    private int _personId;

    public UserCanonicalRoutesE2ETests(ApiHostE2EFixture<UserCanonicalRoutesE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, UniqueName("admin"));
        _personName = UniqueName("person");
        _person = await IdentityTestUsers.CreatePersonAsync(_fixture, _personName);
        _personId = await IdentityTestUsers.UserIdAsync(_fixture, _personName);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(Credential.Jwt, "/auth/me", "/api/v2/users/me")]
    [InlineData(Credential.ApiKey, "/auth/me", "/api/v2/users/me")]
    [InlineData(Credential.Jwt, "/api/permissions/me", "/api/v2/users/me/permissions")]
    [InlineData(Credential.ApiKey, "/api/permissions/me", "/api/v2/users/me/permissions")]
    public async Task CallersOwnAccount_CanonicalAnswersExactlyWhatLegacyAnswers(Credential credential, string legacyPath, string canonicalPath)
    {
        var legacy = await _person.SendAsync(_fixture.Client, credential, HttpMethod.Get, legacyPath, spaceId: null);
        var canonical = await _person.SendAsync(_fixture.Client, credential, HttpMethod.Get, canonicalPath, spaceId: null);

        canonical.Status.ShouldBe(legacy.Status);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Fact]
    public async Task Me_IsTheCallersAccount()
    {
        var me = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/me", spaceId: null);

        me.Status.ShouldBe(HttpStatusCode.OK);
        me.Data!["id"]!.GetValue<int>().ShouldBe(_personId);
        me.Data!["userName"]!.GetValue<string>().ShouldBe(_personName);
    }

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task List_PagesTheLegacyList_InIdOrder(Credential credential)
    {
        var legacy = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, "/api/users/list");
        var canonical = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?take={PagedRequest.MaxTake}");
        var page = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"{Base}?skip=1&take=1");

        var legacyItems = legacy.Data!.AsArray().OrderBy(u => u!["id"]!.GetValue<int>()).Select(u => u!.ToJsonString()).ToList();

        canonical.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Data!["items"]!.AsArray().Select(u => u!.ToJsonString()).ShouldBe(legacyItems);
        canonical.Data!["totalCount"]!.GetValue<int>().ShouldBe(legacyItems.Count);
        page.Data!["items"]!.AsArray().Select(u => u!.ToJsonString()).ShouldBe([legacyItems[1]]);
    }

    [Theory]
    [InlineData("take=0")]
    [InlineData("take=501")]
    [InlineData("skip=-1")]
    public async Task List_InvalidPaging_Answers400(string query)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}?{query}");

        answer.Status.ShouldBe(HttpStatusCode.BadRequest);
        answer.Code.ShouldBe(400);
    }

    [Theory]
    [InlineData("GET", "/api/users/list", "GET", Base, false)]
    [InlineData("POST", "/auth/users/{0}/status", "PUT", Base + "/{0}/status", true)]
    [InlineData("POST", "/auth/change-password", "POST", Base + "/{0}/password", true)]
    public async Task PermissionDenied_LegacyAnswersHttp200_CanonicalAnswersHttp403_WithTheSameEnvelope(string legacyMethod, string legacyPath, string canonicalMethod, string canonicalPath, bool hasBody)
    {
        var adminId = await AdminIdAsync();
        object body = hasBody ? $$"""{"userId":{{adminId}},"isDisabled":false,"newPassword":"abcdef"}""" : null;

        var legacy = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(legacyMethod), string.Format(legacyPath, adminId), body, spaceId: null);
        var canonical = await _person.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(canonicalMethod), string.Format(canonicalPath, adminId), body, spaceId: null);

        legacy.Status.ShouldBe(HttpStatusCode.OK);
        canonical.Status.ShouldBe(HttpStatusCode.Forbidden);
        canonical.Raw.ShouldBe(legacy.Raw);
    }

    [Theory]
    [InlineData(Credential.Jwt, "PUT", "/status", """{"isDisabled":true}""")]
    [InlineData(Credential.ApiKey, "PUT", "/status", """{"isDisabled":true}""")]
    [InlineData(Credential.Jwt, "POST", "/password", """{"newPassword":"abcdef"}""")]
    [InlineData(Credential.ApiKey, "POST", "/password", """{"newPassword":"abcdef"}""")]
    public async Task MissingUser_CanonicalAnswers404_LegacyAnswered200WithCode500(Credential credential, string method, string suffix, string body)
    {
        var canonical = await _admin.SendAsync(_fixture.Client, credential, new HttpMethod(method), $"{Base}/{Missing}{suffix}", body);

        canonical.Status.ShouldBe(HttpStatusCode.NotFound, canonical.Raw);
        canonical.Code.ShouldBe(404);
        canonical.Body!["msg"]!.GetValue<string>().ShouldBe($"User {Missing} not found");
    }

    [Fact]
    public async Task Status_TheRouteIdWins_OverTheBody_AndTheSelfRuleIsKept()
    {
        var adminId = await AdminIdAsync();

        var disabled = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{_personId}/status", $$"""{"userId":{{adminId}},"isDisabled":true}""");
        var person = await _fixture.GetUserByIdAsync(_personId);
        var self = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{adminId}/status", """{"isDisabled":true}""");
        var enabled = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{_personId}/status", """{"isDisabled":false}""");

        disabled.Status.ShouldBe(HttpStatusCode.OK, disabled.Raw);
        person!.IsDisabled.ShouldBeTrue("the user the URL names is the one disabled");
        (await _fixture.GetUserByIdAsync(adminId))!.IsDisabled.ShouldBeFalse("a user id in the body must never redirect the change");
        self.Code.ShouldBe(500);
        self.Body!["msg"]!.GetValue<string>().ShouldBe("Cannot disable your own account");
        enabled.Status.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(Credential.Jwt, "/auth/me", HttpStatusCode.Unauthorized)]
    [InlineData(Credential.Jwt, Base + "/me", HttpStatusCode.Unauthorized)]
    [InlineData(Credential.Jwt, Base + "/me/permissions", HttpStatusCode.Unauthorized)]
    [InlineData(Credential.ApiKey, Base + "/me", HttpStatusCode.OK)]
    public async Task DisablingAUser_EndsTheAccessTheyAlreadyHold_AndEnablingGivesBackOnlyAnApiKey(Credential credential, string path, HttpStatusCode enabledAgain)
    {
        var before = await _person.SendAsync(_fixture.Client, credential, HttpMethod.Get, path, spaceId: null);

        await SetPersonDisabledAsync(true);

        var disabled = await _person.SendAsync(_fixture.Client, credential, HttpMethod.Get, path, spaceId: null);
        var others = await _admin.SendAsync(_fixture.Client, credential, HttpMethod.Get, path, spaceId: null);

        await SetPersonDisabledAsync(false);

        var enabled = await _person.SendAsync(_fixture.Client, credential, HttpMethod.Get, path, spaceId: null);

        before.Status.ShouldBe(HttpStatusCode.OK, before.Raw);
        disabled.Status.ShouldBe(HttpStatusCode.Unauthorized, "a sign-in from before the account was disabled must stop working at once, not when its token expires");
        others.Status.ShouldBe(HttpStatusCode.OK, "nobody else's sign-in ends");
        enabled.Status.ShouldBe(enabledAgain, enabled.Raw);
    }

    [Fact]
    public async Task MyPassword_ChangesTheCallersOwnPassword_WhateverTheBodyNames()
    {
        var adminId = await AdminIdAsync();

        var wrong = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/me/password", $$"""{"userId":{{adminId}},"currentPassword":"wrong-password","newPassword":"abcdef"}""", spaceId: null);
        var changed = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"{Base}/me/password", $$"""{"userId":{{adminId}},"currentPassword":"{{IdentityTestUsers.Password}}","newPassword":"changed-1"}""", spaceId: null);

        wrong.Status.ShouldBe(HttpStatusCode.Unauthorized);
        wrong.Body!["msg"]!.GetValue<string>().ShouldBe("Current password is incorrect");
        changed.Status.ShouldBe(HttpStatusCode.OK, changed.Raw);
        (await _fixture.LoginAsync(_personName, "changed-1")).UserAccount.Id.ShouldBe(_personId);

        await _person.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/me/password", $$"""{"currentPassword":"changed-1","newPassword":"{{IdentityTestUsers.Password}}"}""", spaceId: null);
    }

    [Fact]
    public async Task UserPassword_AnAdministratorResetsTheUserTheRouteNames()
    {
        var other = UniqueName("other");
        var otherId = (await _fixture.CreateUserAsync(other, IdentityTestUsers.Password)).UserAccount.Id;

        var reset = await _admin.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/{_personId}/password", $$"""{"userId":{{otherId}},"newPassword":"reset-by-admin"}""");

        reset.Status.ShouldBe(HttpStatusCode.OK, reset.Raw);
        (await _fixture.LoginAsync(_personName, "reset-by-admin")).UserAccount.Id.ShouldBe(_personId);
        (await _fixture.LoginAsync(other, IdentityTestUsers.Password)).UserAccount.Id.ShouldBe(otherId, "the user the body names keeps its password");

        await _admin.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Post, $"{Base}/{_personId}/password", $$"""{"newPassword":"{{IdentityTestUsers.Password}}"}""");
    }

    [Theory]
    [InlineData("GET", "/auth/me", "</api/v2/users/me>")]
    [InlineData("POST", "/auth/change-password", "</api/v2/users>")]
    [InlineData("POST", "/auth/users/{0}/status", "</api/v2/users/{0}/status>")]
    [InlineData("GET", "/api/users/list", "</api/v2/users>")]
    [InlineData("GET", "/api/permissions/me", "</api/v2/users/me/permissions>")]
    public async Task LegacyRoutes_AdvertiseTheirCanonicalSuccessor(string method, string path, string link)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), string.Format(path, _personId), method == "POST" ? """{"isDisabled":false}""" : null);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldNotBeNull();
        answer.Header("Link").ShouldBe($"{string.Format(link, _personId)}; rel=\"successor-version\"");
    }

    [Theory]
    [InlineData("GET", Base + "/me")]
    [InlineData("GET", Base + "/me/permissions")]
    [InlineData("GET", Base)]
    public async Task CanonicalRoutes_AdvertiseNoDeprecation(string method, string path)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), path);

        answer.Status.ShouldBe(HttpStatusCode.OK);
        answer.Header("Deprecation").ShouldBeNull();
        answer.Header("Link").ShouldBeNull();
    }

    private async Task SetPersonDisabledAsync(bool isDisabled)
    {
        var answer = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Put, $"{Base}/{_personId}/status", new { isDisabled });

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);
    }

    private async Task<int> AdminIdAsync() => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"{Base}/me")).Data!["id"]!.GetValue<int>();

    private static string UniqueName(string prefix) => $"{prefix}-{Guid.NewGuid():N}";
}
