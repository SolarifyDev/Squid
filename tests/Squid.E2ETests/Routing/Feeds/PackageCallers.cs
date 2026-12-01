using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Routing.Feeds;

public enum PackageCredential { Jwt, ApiKey }

/// <summary>What the hosted API answered: HTTP status, raw body, parsed envelope and headers.</summary>
public sealed record PackageAnswer(HttpStatusCode Status, string Raw, JsonNode Body, HttpResponseHeaders Headers)
{
    public int Code => Body?["code"]?.GetValue<int>() ?? 0;

    public JsonNode Data => Body?["data"];

    public string Header(string name) => Headers.TryGetValues(name, out var values) ? string.Join(",", values) : null;

    /// <summary>The envelope without its <c>code</c> and <c>msg</c>, for comparing a legacy and a canonical answer whose statuses differ by design.</summary>
    public string WithoutStatus()
    {
        var clone = Body!.DeepClone().AsObject();

        clone.Remove("code");
        clone.Remove("msg");

        return clone.ToJsonString();
    }
}

/// <summary>A user that calls the hosted API with its JWT or its API key, in a space sent as <c>X-Space-Id</c>.</summary>
public sealed record PackageCaller(int UserId, string Jwt, string ApiKey)
{
    public Task<PackageAnswer> SendAsync(HttpClient client, PackageCredential credential, HttpMethod method, string path, object body = null, int? spaceId = 1) => SendContentAsync(client, credential, method, path, ToContent(body), spaceId);

    public async Task<PackageAnswer> SendContentAsync(HttpClient client, PackageCredential credential, HttpMethod method, string path, HttpContent content, int? spaceId = 1)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };

        if (credential == PackageCredential.Jwt) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Jwt);
        else request.Headers.Add("X-API-KEY", ApiKey);

        if (spaceId != null) request.Headers.Add("X-Space-Id", spaceId.ToString());

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var raw = await response.Content.ReadAsStringAsync().ConfigureAwait(false);

        return new PackageAnswer(response.StatusCode, raw, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), response.Headers);
    }

    private static HttpContent ToContent(object body) => body == null ? null : new StringContent(body as string ?? JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}

/// <summary>
/// Creates callers holding real built-in roles through teams, as an operator would: a role in each given space and, for an administrator,
/// <see cref="BuiltInRoles.SystemAdministrator"/> at system level. Each caller has a JWT and an API key.
/// </summary>
public static class PackageCallers
{
    private const string Password = "123456";

    public static Task<PackageCaller> InSpacesAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, BuiltInRoleDefinition role, params int[] spaceIds) => CreateAsync(fixture, [.. spaceIds.Select(s => (role, (int?)s))]);

    public static Task<PackageCaller> AdministratorAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture) => CreateAsync(fixture, [(BuiltInRoles.SystemAdministrator, null), (BuiltInRoles.SpaceOwner, 1)]);

    private static async Task<PackageCaller> CreateAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, (BuiltInRoleDefinition Role, int? SpaceId)[] grants)
    {
        var userName = $"packages-e2e-{Guid.NewGuid():N}";
        var apiKey = $"packages-e2e-key-{Guid.NewGuid():N}";
        var user = await fixture.CreateUserAsync(userName, Password).ConfigureAwait(false);

        foreach (var grant in grants) await fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>((teams, roles, scopedRoles) => GrantAsync(teams, roles, scopedRoles, user.UserAccount.Id, grant)).ConfigureAwait(false);

        await fixture.AddApiKeyAsync(user.UserAccount.Id, apiKey).ConfigureAwait(false);

        return new PackageCaller(user.UserAccount.Id, (await fixture.LoginAsync(userName, Password).ConfigureAwait(false)).AccessToken, apiKey);
    }

    // One team per grant, in the grant's space (a system-level grant's team lives in space 1); the role is held at the grant's level.
    private static async Task GrantAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, int userId, (BuiltInRoleDefinition Role, int? SpaceId) grant)
    {
        var team = new Team { Name = $"packages-e2e-team-{userId}-{Guid.NewGuid():N}", SpaceId = grant.SpaceId ?? 1 };

        await teams.AddAsync(team).ConfigureAwait(false);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId }).ConfigureAwait(false);

        var role = await roles.GetByNameAsync(grant.Role.Name).ConfigureAwait(false) ?? await AddRoleAsync(roles, grant.Role).ConfigureAwait(false);

        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = grant.SpaceId }).ConfigureAwait(false);
    }

    private static async Task<UserRole> AddRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var role = new UserRole { Name = definition.Name, IsBuiltIn = true };

        await roles.AddAsync(role).ConfigureAwait(false);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList()).ConfigureAwait(false);

        return role;
    }
}
