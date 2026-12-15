using Shouldly;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Squid.Api.Assistant;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Models.Assistant;

namespace Squid.E2ETests.Assistant;

/// <summary>What the assistant executor tests share: the executor and the ambient accessor of the hosted API, who a caller is, and a little SQL.</summary>
public static class AssistantTestSupport
{
    public static IAssistantToolExecutor ExecutorOf<T>(ApiHostE2EFixture<T> fixture) => fixture.Services.GetRequiredService<IAssistantToolExecutor>();

    public static IHttpContextAccessor AccessorOf<T>(ApiHostE2EFixture<T> fixture) => fixture.Services.GetRequiredService<IHttpContextAccessor>();

    public static int UserIdOf(RoutingCaller caller) => int.Parse(new JwtSecurityTokenHandler().ReadJwtToken(caller.Jwt).Claims.First(c => c.Type is ClaimTypes.NameIdentifier or "nameid").Value);

    public static AssistantToolCall Call(int userId, int spaceId, string tool, object arguments = null) => new(userId, spaceId, tool, arguments == null ? null : System.Text.Json.JsonSerializer.Serialize(arguments));

    public static JsonNode StructuredOf(AssistantToolResult result) => JsonNode.Parse(result.StructuredJson)!;

    public static Task<string> ScalarAsync<T>(ApiHostE2EFixture<T> fixture, string sql) => fixture.Run<SquidDbContext, string>(async db =>
    {
        await using var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return (await command.ExecuteScalarAsync())?.ToString();
    });

    public static async Task SetAgentAccessAsync<T>(ApiHostE2EFixture<T> fixture, RoutingCaller administrator, int spaceId, int access)
    {
        // A system administrator is no member of the space, so it names the space in the body instead of X-Space-Id.
        var set = await administrator.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Put, "/api/v2/spaces/agent-policy", new { spaceId, agentAccess = access, mediumRiskMode = 1 }, spaceId: null);

        set.Status.ShouldBe(System.Net.HttpStatusCode.OK, set.Raw);
    }

    // A project with a release of its (empty) deployment process, and an environment its lifecycle allows: deployable.
    public static async Task<(DeliveryWorld World, int ReleaseId)> ReleaseWorldAsync<T>(ApiHostE2EFixture<T> fixture)
    {
        var world = await DeliverySeed.CreateAsync(fixture, $"wg-{Guid.NewGuid():N}"[..20]);
        var snapshotId = 0;

        await fixture.Run<SquidDbContext, IDeploymentSnapshotService>(async (db, snapshots) =>
        {
            var processId = await db.Set<Project>().Where(p => p.Id == world.ProjectId).Select(p => p.DeploymentProcessId).SingleAsync();

            snapshotId = (await snapshots.SnapshotProcessFromIdAsync(processId)).Id;
        });

        var release = new Release { Version = "1.0.0", ProjectId = world.ProjectId, ChannelId = world.ChannelId, ProjectDeploymentProcessSnapshotId = snapshotId, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow };

        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(release);
            await unitOfWork.SaveChangesAsync();
        });

        return (world, release.Id);
    }
}
