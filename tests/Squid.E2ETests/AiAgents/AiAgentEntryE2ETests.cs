using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.ApplicationModels;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Api.AiAgents;
using Squid.Api.Mcp;
using Squid.Api.Controllers;
using Squid.Api.Routing;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Teams;
using Squid.E2ETests.Authentication;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.ProjectGroup;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// High fidelity: the production API host (<c>UseAiAgentEntry()</c> where Startup places it, JWT and API-key authentication, canonical routes,
/// the Mediator pipeline with the agent gate, EF SaveChanges document audit) on a TestServer over a real, isolated Postgres database. Production
/// maps no AI-agent-only entry yet, so this host alone marks one endpoint with <see cref="AiAgentEntryMetadata"/>: the canonical
/// <c>POST api/v2/project-groups</c>. Its legacy twin <c>POST api/project-groups/create</c> runs the same command unmarked. A person's JWT or User
/// key through the marked route is an AI agent's call (the agent gate asks for an Idempotency-Key, the audit event records <c>Mcp</c>); the same
/// credential on the unmarked route is exactly what it was before.
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class AiAgentEntryE2ETests : IClassFixture<AiAgentEntryE2ETests.MarkedEntryFixture>
{
    private const string Password = "123456";
    private const string Marked = "/api/v2/project-groups";
    private const string Unmarked = "/api/project-groups/create";

    private readonly MarkedEntryFixture _fixture;

    public AiAgentEntryE2ETests(MarkedEntryFixture fixture)
    {
        _fixture = fixture;
    }

    public enum Credential
    {
        Jwt,
        UserKey
    }

    [Theory]
    [InlineData(Credential.Jwt, Marked, CallerOrigin.Mcp)]
    [InlineData(Credential.UserKey, Marked, CallerOrigin.Mcp)]
    [InlineData(Credential.Jwt, Unmarked, CallerOrigin.None)]
    [InlineData(Credential.UserKey, Unmarked, CallerOrigin.None)]
    public async Task TheEventOrigin_IsTheEntrys_WhateverTheCredential(Credential credential, string path, CallerOrigin expected)
    {
        var (jwt, apiKey) = await CredentialsAsync(credential);
        var name = $"entry-{Guid.NewGuid():N}";

        var sent = await CreateProjectGroupAsync(path, jwt, apiKey, name, idempotencyKey: $"entry-{Guid.NewGuid():N}");

        ((int)sent.Status / 100).ShouldBe(2, sent.Raw);
        (await OriginOfCreationAsync(name)).ShouldBe(expected);
    }

    // A direct Low change by an AI agent needs an Idempotency-Key; a person never does. The marked route makes the person's key an agent's.
    [Theory]
    [InlineData(Marked, "IdempotencyKeyRequired")]
    [InlineData(Unmarked, null)]
    public async Task TheAgentGate_AppliesThroughTheMarkedRouteOnly(string path, string expectedErrorKind)
    {
        var (jwt, apiKey) = await CredentialsAsync(Credential.UserKey);
        var name = $"gate-{Guid.NewGuid():N}";

        var sent = await CreateProjectGroupAsync(path, jwt, apiKey, name, idempotencyKey: null);

        sent.Body?["errorKind"]?.GetValue<string>().ShouldBe(expectedErrorKind, sent.Raw);
        sent.Status.ShouldBe(expectedErrorKind == null ? HttpStatusCode.OK : (HttpStatusCode)428, sent.Raw);
        (await CreatedCountAsync(name)).ShouldBe(expectedErrorKind == null ? 1 : 0);
    }

    // Only what this fixture marked and the MCP endpoint carry the metadata, so every REST route is unchanged.
    [Fact]
    public void OnlyTheEndpointThisHostMarked_AndTheMcpEndpoint_AreAiAgentEntries()
    {
        var marked = _fixture.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Where(e => e.Metadata.GetMetadata<AiAgentEntryMetadata>() != null).ToList();

        // The endpoint this host marked, and the MCP endpoint's two (POST, and the GET/DELETE that answer 405).
        marked.Select(e => e.RoutePattern.RawText).ShouldBe(["api/v2/project-groups", $"{McpEndpoint.Path}/", $"{McpEndpoint.Path}/"], ignoreOrder: true);
        marked.ShouldAllBe(e => e.Metadata.GetMetadata<AiAgentEntryMetadata>()!.Origin == CallerOrigin.Mcp);
    }

    private sealed record Sent(HttpStatusCode Status, JsonNode Body, string Raw);

    private async Task<Sent> CreateProjectGroupAsync(string path, string jwt, string apiKey, string name, string idempotencyKey)
    {
        var spaceId = await DefaultSpaceIdAsync();
        var body = new { ProjectGroup = new CreateOrUpdateProjectGroupModel { Name = name, Slug = name, Description = "", SpaceId = spaceId } };

        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Post, path) { Jwt = jwt, ApiKey = apiKey, SpaceId = spaceId, Body = body, IdempotencyKey = idempotencyKey }.ToRequest());
        var raw = await response.Content.ReadAsStringAsync();

        return new Sent(response.StatusCode, string.IsNullOrEmpty(raw) ? null : JsonNode.Parse(raw), raw);
    }

    private async Task<CallerOrigin?> OriginOfCreationAsync(string name)
    {
        var groupId = await _fixture.Run<IRepository, int>(r => r.QueryNoTracking<ProjectGroup>(g => g.Name == name).Select(g => g.Id).SingleAsync());
        var created = await _fixture.Run<IRepository, List<Event>>(r => r.QueryNoTracking<Event>(e => e.Category == EventCategory.DocumentCreated && e.DocumentId == groupId).ToListAsync());

        return created.Single(e => e.ReferencesJson.Contains(name)).Origin;
    }

    private Task<int> CreatedCountAsync(string name) => _fixture.Run<IRepository, int>(r => r.QueryNoTracking<ProjectGroup>(g => g.Name == name).CountAsync());

    /// <summary>A fresh Space Owner of the default space (the seeded administrators team) with a JWT, or with a User key it created for itself.</summary>
    private async Task<(string Jwt, string ApiKey)> CredentialsAsync(Credential credential)
    {
        var userName = $"entry-{Guid.NewGuid():N}";
        var user = await _fixture.CreateUserAsync(userName, Password);

        await _fixture.Run<ITeamDataProvider>(teams => JoinAdministratorsAsync(teams, user.UserAccount.Id));

        var jwt = (await _fixture.LoginAsync(userName, Password)).AccessToken;

        return credential == Credential.Jwt ? (jwt, null) : (null, await UserKeyAsync(jwt));
    }

    private async Task<string> UserKeyAsync(string jwt)
    {
        using var response = await _fixture.Client.SendAsync(new ApiCall(HttpMethod.Post, "/api/v2/users/me/api-keys") { Jwt = jwt, Body = new JsonObject { ["purpose"] = $"entry e2e {Guid.NewGuid():N}" } }.ToRequest());

        return JsonNode.Parse(await response.Content.ReadAsStringAsync())!["data"]!["apiKey"]!.GetValue<string>();
    }

    private static async Task JoinAdministratorsAsync(ITeamDataProvider teams, int userId)
    {
        var administrators = (await teams.GetAllBySpaceAsync(0)).Single(t => t.Name == BuiltInTeamNames.Administrators);

        await teams.AddMemberAsync(new TeamMember { TeamId = administrators.Id, UserId = userId });
    }

    private Task<int> DefaultSpaceIdAsync() => _fixture.Run<IRepository, int>(async repository => (await repository.FirstOrDefaultAsync<Space>(s => s.IsDefault)).Id);

    /// <summary>The production host with one test-only AI-agent entry: the canonical create of a project group carries <see cref="AiAgentEntryMetadata"/>.</summary>
    public sealed class MarkedEntryFixture : ApiHostE2EFixture<AiAgentEntryE2ETests>
    {
        protected override void ConfigureTestServices(IServiceCollection services)
        {
            base.ConfigureTestServices(services);

            services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(options => options.Conventions.Add(new MarkCanonicalProjectGroupCreate()));
        }
    }

    // Runs after the canonical route convention (registered later), so the canonical copy of the action exists and only its selector is marked.
    private sealed class MarkCanonicalProjectGroupCreate : IApplicationModelConvention
    {
        public void Apply(ApplicationModel application)
        {
            var selectors = application.Controllers.Where(c => c.ControllerType == typeof(ProjectGroupController)).SelectMany(c => c.Actions).Where(a => a.ActionMethod.Name == nameof(ProjectGroupController.CreateProjectGroupAsync)).SelectMany(a => a.Selectors).Where(s => s.EndpointMetadata.OfType<CanonicalRouteMetadata>().Any());

            foreach (var selector in selectors) selector.EndpointMetadata.Add(new AiAgentEntryMetadata(CallerOrigin.Mcp));
        }
    }
}

