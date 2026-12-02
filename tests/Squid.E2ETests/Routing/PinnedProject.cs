using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.Routing;

/// <summary>The ids of a project created through the legacy project create, with the deployment process and variable set it comes with.</summary>
public sealed record PinnedProject(int ProjectId, int ProcessId, int VariableSetId, int LifecycleId)
{
    /// <summary>Seeds a project group and a lifecycle in space 1, then creates a project in them through <c>POST api/projects/create</c> as <paramref name="jwt"/>.</summary>
    public static async Task<PinnedProject> CreateAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string jwt, string name)
    {
        var group = new ProjectGroup { Name = $"{name}-group", Slug = $"{name}-group", Description = string.Empty, SpaceId = 1 };
        var lifecycle = new Lifecycle { Name = $"{name}-lifecycle", Slug = $"{name}-lifecycle", SpaceId = 1 };

        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(group).ConfigureAwait(false);
            await repository.InsertAsync(lifecycle).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        var project = await CreateProjectAsync(fixture.Client, jwt, $"{{\"project\":{{\"name\":\"{name}\",\"projectGroupId\":{group.Id},\"lifecycleId\":{lifecycle.Id},\"json\":\"{{}}\",\"spaceId\":1}}}}").ConfigureAwait(false);

        return new PinnedProject(project["id"]!.GetValue<int>(), project["deploymentProcessId"]!.GetValue<int>(), project["variableSetId"]!.GetValue<int>(), lifecycle.Id);
    }

    private static async Task<JsonNode> CreateProjectAsync(HttpClient client, string jwt, string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/projects/create") { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        request.Headers.Add("X-Space-Id", "1");

        using var response = await client.SendAsync(request).ConfigureAwait(false);
        var answer = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));

        return answer!["data"] ?? throw new InvalidOperationException($"Creating the pinned project failed: {answer}");
    }
}
