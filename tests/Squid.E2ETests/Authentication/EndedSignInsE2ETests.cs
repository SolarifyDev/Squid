using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Shouldly;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Settings.Authentication;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High fidelity: what ends a web sign-in before its token expires — the person changing their password, an administrator resetting it or
/// disabling the account — over HTTP through the real API host (JWT and API-key authentication, MVC, the Mediator pipeline) on a TestServer
/// over a real, isolated Postgres database, through the legacy and the canonical routes. Also what must carry on: the browser the change was
/// made in, API keys, other people's sign-ins, and sign-ins issued before tokens carried a version.
/// </summary>
[Trait("Category", "E2E")]
public class EndedSignInsE2ETests : IClassFixture<ApiHostE2EFixture<EndedSignInsE2ETests>>, IAsyncLifetime
{
    private const string Original = IdentityTestUsers.Password;
    private const string GivenByAdministrator = "given-by-admin";
    private const string Chosen = "chosen-by-the-person";
    private const string MyPassword = "/api/v2/users/me/password";
    private const string SignIn = "/auth/login";
    private const string VersionClaim = "squid:sign_in_version";

    private readonly ApiHostE2EFixture<EndedSignInsE2ETests> _fixture;

    private RoutingCaller _admin;
    private RoutingCaller _person;
    private string _personName;
    private int _personId;

    public EndedSignInsE2ETests(ApiHostE2EFixture<EndedSignInsE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _admin = await IdentityTestUsers.CreateAdministratorAsync(_fixture, $"admin-{Guid.NewGuid():N}");
        _personName = $"person-{Guid.NewGuid():N}";
        _person = await IdentityTestUsers.CreatePersonAsync(_fixture, _personName);
        _personId = await IdentityTestUsers.UserIdAsync(_fixture, _personName);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("/auth/change-password")]
    [InlineData(MyPassword)]
    [InlineData("/api/v2/users/{0}/password")]
    public async Task ChangingTheirOwnPassword_KeepsThisBrowserSignedIn_AndEndsEveryOtherSignIn(string route)
    {
        var anotherDevice = (await _fixture.LoginAsync(_personName, Original)).AccessToken;

        var changed = await ChangeOwnPasswordAsync(_person, Credential.Jwt, route, Original);

        changed.Status.ShouldBe(HttpStatusCode.OK, changed.Raw);
        (await StatusOfAsync(NewSignInOf(changed))).ShouldBe(HttpStatusCode.OK, "the answer's sign-in is how the browser that made the change carries on");
        (await StatusOfAsync(_person.Jwt)).ShouldBe(HttpStatusCode.Unauthorized, "the sign-in the change was made with was made before it as well");
        (await StatusOfAsync(anotherDevice)).ShouldBe(HttpStatusCode.Unauthorized, "a sign-in on another device must stop working at once, not when its token expires");
        (await StatusOfAsync(_admin.Jwt)).ShouldBe(HttpStatusCode.OK, "nobody else's sign-in ends");
        (await StatusOfApiKeyAsync()).ShouldBe(HttpStatusCode.OK, "an API key is not a sign-in");
    }

    [Theory]
    [InlineData("/auth/change-password")]
    [InlineData("/api/v2/users/{0}/password")]
    public async Task AnAdministratorsReset_EndsEverySignIn_AndTheForcedChangeNeedsNoSecondOne(string route)
    {
        var reset = await _admin.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, string.Format(route, _personId), new { userId = _personId, newPassword = GivenByAdministrator });

        reset.Code.ShouldBe(200, reset.Raw);
        reset.Body!.AsObject().ContainsKey("data").ShouldBeFalse("a reset hands nobody a sign-in");
        (await StatusOfAsync(_person.Jwt)).ShouldBe(HttpStatusCode.Unauthorized);
        (await StatusOfAsync(_admin.Jwt)).ShouldBe(HttpStatusCode.OK, "nobody else's sign-in ends");
        (await StatusOfApiKeyAsync()).ShouldBe(HttpStatusCode.OK, "an API key is not a sign-in");

        var signIn = await SignInAsync(GivenByAdministrator);
        var changed = await ChangeOwnPasswordAsync(new RoutingCaller(NewSignInOf(signIn), null), Credential.Jwt, route, GivenByAdministrator);

        signIn.Data!["mustChangePassword"]!.GetValue<bool>().ShouldBeTrue();
        (await StatusOfAsync(NewSignInOf(changed))).ShouldBe(HttpStatusCode.OK, "the person signed in a moment ago and must not be asked to again");
        (await SignInAsync(Chosen)).Data!["mustChangePassword"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Theory]
    [InlineData("POST", "/auth/users/{0}/status")]
    [InlineData("PUT", "/api/v2/users/{0}/status")]
    public async Task EnablingADisabledAccountAgain_RevivesNoSignIn_ButTheyCanSignInAgain(string method, string route)
    {
        await SetDisabledAsync(true);
        await SetDisabledAsync(false);

        (await StatusOfAsync(_person.Jwt)).ShouldBe(HttpStatusCode.Unauthorized, "disabling an account ends its sign-ins for good");
        (await StatusOfAsync(NewSignInOf(await SignInAsync(Original)))).ShouldBe(HttpStatusCode.OK);
        (await StatusOfApiKeyAsync()).ShouldBe(HttpStatusCode.OK, "an API key works again with its account");

        async Task SetDisabledAsync(bool isDisabled) => (await _admin.SendAsync(_fixture.Client, Credential.Jwt, new HttpMethod(method), string.Format(route, _personId), new { isDisabled })).Code.ShouldBe(200);
    }

    [Fact]
    public async Task ChangingTheirOwnPasswordWithAnApiKey_EndsTheSignIns_AndHandsOutNone()
    {
        var changed = await ChangeOwnPasswordAsync(_person, Credential.ApiKey, MyPassword, Original);

        changed.Status.ShouldBe(HttpStatusCode.OK, changed.Raw);
        changed.Body!.AsObject().ContainsKey("data").ShouldBeFalse("a key was used, so there is no browser to keep signed in");
        (await StatusOfAsync(_person.Jwt)).ShouldBe(HttpStatusCode.Unauthorized);
        (await StatusOfApiKeyAsync()).ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("not-the-password", Chosen)]
    [InlineData(Original, "short")]
    public async Task AChangeThatIsRefused_EndsNoSignIn(string currentPassword, string newPassword)
    {
        var refused = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, MyPassword, new { currentPassword, newPassword }, spaceId: null);

        refused.Code.ShouldNotBe(200);
        (await StatusOfAsync(_person.Jwt)).ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(MyPassword)]
    [InlineData("/auth/change-password")]
    [InlineData(SignIn)]
    public async Task AChangeThatLosesToAnotherOne_SaysSoPlainly_AndIsNotMade(string route)
    {
        await using var scope = _fixture.Services.CreateAsyncScope();
        var anotherServer = scope.ServiceProvider.GetRequiredService<SquidDbContext>().Database;
        await anotherServer.ExecuteSqlAsync($"UPDATE user_account SET password_hash = {AsAnOlderVersionStoredIt(Original)} WHERE id = {_personId}");
        await using var anotherChange = await anotherServer.BeginTransactionAsync();
        await anotherServer.ExecuteSqlAsync($"UPDATE user_account SET sign_in_version = sign_in_version + 1 WHERE id = {_personId}");

        var losing = route == SignIn ? SignInAsync(Original) : ChangeOwnPasswordAsync(_person, Credential.Jwt, route, Original);
        await WaitUntilSomebodyWaitsForAsync(anotherServer);
        await anotherChange.CommitAsync();
        var lost = await losing;

        lost.Code.ShouldBe(409, lost.Raw);
        lost.Body!["msg"]!.GetValue<string>().ShouldBe("This account was changed at the same time from somewhere else. Try again.");
        (await SignInAsync(Original)).Code.ShouldBe(200, "the password is still the one from before");
    }

    [Fact]
    public async Task ASignInFromBeforeSignInsCarriedAVersion_WorksUntilThePasswordChanges()
    {
        var fromThePreviousRelease = WithoutVersion(_person.Jwt);

        var afterTheUpgrade = await StatusOfAsync(fromThePreviousRelease);
        await ChangeOwnPasswordAsync(_person, Credential.Jwt, MyPassword, Original);
        var afterTheChange = await StatusOfAsync(fromThePreviousRelease);

        afterTheUpgrade.ShouldBe(HttpStatusCode.OK, "upgrading the server must sign nobody out");
        afterTheChange.ShouldBe(HttpStatusCode.Unauthorized);
    }

    /// <summary>Returns once a request has read the account and stands at the row this transaction has changed but not committed.</summary>
    private static async Task WaitUntilSomebodyWaitsForAsync(DatabaseFacade transaction)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            if (await transaction.SqlQuery<bool>($"SELECT EXISTS (SELECT 1 FROM pg_locks WHERE NOT granted AND pg_backend_pid() = ANY (pg_blocking_pids(pid))) AS \"Value\"").SingleAsync()) return;

            await Task.Delay(50);
        }

        throw new TimeoutException("No request reached the locked account within 10 s; see pg_stat_activity for what it is doing instead");
    }

    private Task<RoutingAnswer> ChangeOwnPasswordAsync(RoutingCaller caller, Credential credential, string route, string currentPassword) => caller.SendAsync(_fixture.Client, credential, HttpMethod.Post, string.Format(route, _personId), new { userId = _personId, currentPassword, newPassword = Chosen }, spaceId: null);

    /// <summary>Signs in over HTTP with the header the browser may still send: the sign-in that ended.</summary>
    private Task<RoutingAnswer> SignInAsync(string password) => _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, SignIn, new { userName = _personName, password }, spaceId: null);

    /// <summary>A hash made with fewer rounds than today's: the next sign-in saves the account to store the password again.</summary>
    private static string AsAnOlderVersionStoredIt(string password) => new PasswordHasher<UserAccount>(Options.Create(new PasswordHasherOptions { IterationCount = 1000 })).HashPassword(null, password);

    private static string NewSignInOf(RoutingAnswer answer)
    {
        var signIn = answer.Data?["accessToken"]?.GetValue<string>();

        signIn.ShouldNotBeNullOrEmpty(answer.Raw);

        return signIn;
    }

    private async Task<HttpStatusCode> StatusOfAsync(string jwt) => (await new RoutingCaller(jwt, null).SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, "/api/v2/users/me", spaceId: null)).Status;

    private async Task<HttpStatusCode> StatusOfApiKeyAsync() => (await _person.SendAsync(_fixture.Client, Credential.ApiKey, HttpMethod.Get, "/api/v2/users/me", spaceId: null)).Status;

    /// <summary>The same sign-in as the previous release issued it: signed with the server's own key, naming no version.</summary>
    private string WithoutVersion(string jwt)
    {
        var payload = new JwtSecurityTokenHandler().ReadJwtToken(jwt).Payload;
        var key = Encoding.UTF8.GetBytes(_fixture.Services.GetRequiredService<JwtSymmetricKeySetting>().Value.PadRight(256 / 8, '\0'));

        payload.Remove(VersionClaim).ShouldBeTrue("a sign-in names its version");

        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(new JwtHeader(new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256)), payload));
    }
}
