using System.Net;
using System.Net.Http;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.LiveEvents;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Publishing;
using Xunit;

namespace Squid.E2ETests.Routing;

/// <summary>The same way over HTTP for a publish that failed: a person reads the text, gives its fingerprint back and follows the answer; an AI agent gets neither.</summary>
public partial class PackageAdviceE2ETests
{
    private const string Secret = "green-cow-charger-99";

    private sealed record FailureQuestion(string TextSha256, string Provider, string Model);

    private FailureQuestion Agree(string sha) => new(sha, fixture.Model.Address, "m1");

    // Published through the API, then ended as a run that failed leaves it: nothing here has a server to run on.
    private async Task<string> PublishAndFailAsync(DeliveryCaller publisher)
    {
        var (packagePath, _) = await PushAsync();
        var packageId = packagePath.Split('/')[4];
        var machineId = await ServerIdAsync();
        var published = await _api.PostAsync(publisher, "/api/v2/apps/publish", new { name = packageId, machineId, packageId, version = "1.0.0", variables = new[] { new { name = "API_KEY", value = Secret, isSensitive = true } } });

        published.Status.ShouldBe(HttpStatusCode.OK, published.Raw);

        var taskId = published.Data!["taskId"]!.GetValue<int>();

        await FailAsync(taskId, machineId);

        return $"/api/v2/apps/{published.Data["projectId"]!.GetValue<int>()}/failures/{taskId}/advice";
    }

    private async Task<int> ServerIdAsync()
    {
        var machineId = 0;

        await fixture.Run<IRepository>(async r => machineId = await r.QueryNoTracking<Machine>(m => m.Name == "web").Select(m => m.Id).FirstOrDefaultAsync());

        if (machineId != 0) return machineId;

        await PackageFiles.SeedPublishTargetAsync(fixture, "web");
        await fixture.Run<IRepository>(async r => machineId = await r.QueryNoTracking<Machine>(m => m.Name == "web").Select(m => m.Id).SingleAsync());

        return machineId;
    }

    private Task FailAsync(int taskId, int machineId) => fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var json = PublishOutcomeJson.With(null, new PublishOutcome { MachineId = machineId, FailureCode = PublishFailureCodes.ExitedAtStart, FailureDetail = "1" });
        var step = new ActivityLog { ServerTaskId = taskId, Name = "Executing on web", NodeType = DeploymentActivityLogNodeType.Action, Status = DeploymentActivityLogNodeStatus.Failed, StartedAt = DateTimeOffset.UtcNow };

        await repository.ExecuteUpdateAsync<ServerTask>(t => t.Id == taskId, s => s.SetProperty(t => t.State, TaskState.Failed).SetProperty(t => t.JSON, json), CancellationToken.None);
        await repository.InsertAsync(step);
        await unitOfWork.SaveChangesAsync();
        await repository.InsertAsync(new ServerTaskLog { ServerTaskId = taskId, ActivityNodeId = step.Id, MessageText = $"refused key {Secret}", OccurredAt = DateTimeOffset.UtcNow, SequenceNumber = 1 });
        await unitOfWork.SaveChangesAsync();
    });

    [Theory]
    [InlineData(Credential.Jwt)]
    [InlineData(Credential.ApiKey)]
    public async Task APersonReadsTheText_AgreesToIt_AndFollowsTheAnswer(Credential credential)
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var path = await PublishAndFailAsync(publisher);
        var before = await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, path);

        before.Status.ShouldBe(HttpStatusCode.OK, before.Raw);
        before.Data!["available"]!.GetValue<bool>().ShouldBeTrue();
        before.Data["text"]!.GetValue<string>().ShouldEndWith("1| refused key [hidden]\n");
        (await _api.SendAsync(publisher, credential, 1, HttpMethod.Get, $"{path}/events")).Status.ShouldBe(HttpStatusCode.NotFound);

        var asked = await _api.SendAsync(publisher, credential, 1, HttpMethod.Post, path, Agree(before.Data["textSha256"]!.GetValue<string>()));
        asked.Status.ShouldBe(HttpStatusCode.OK, asked.Raw);
        asked.Data!["text"].ShouldBeNull();

        await using var stream = await LiveHttpStream.OpenAsync(fixture.Client, LiveHttpStream.Request(new RoutingCaller(publisher.Jwt, publisher.ApiKey), $"{path}/events", credential));
        await stream.Reader.UntilAsync(r => r.Frames.Count == 1, "the first snapshot");
        await AnswerAsync(asked);
        await stream.Reader.UntilAsync(r => r.Frames.Any(f => f.Data["state"]?["status"]?.GetValue<string>() == "Done"), "the end", TimeSpan.FromSeconds(2));

        fixture.Model.Sent().ShouldContain("refused key [hidden]");
        fixture.Model.Sent().ShouldNotContain(Secret);
    }

    [Fact]
    public async Task AnotherText_Is409_WithAKindThePageKnows()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var refused = await _api.PostAsync(publisher, await PublishAndFailAsync(publisher), Agree(new string('a', 64)));

        refused.Status.ShouldBe(HttpStatusCode.Conflict, refused.Raw);
        refused.Raw.ShouldContain("advice_text_changed");
    }

    // What a person has to read themselves, no agent reads for them.
    [Fact]
    public async Task AnAiAgent_NeitherReadsNorAsksNorCancels()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var path = await PublishAndFailAsync(publisher);
        var sha = (await _api.GetAsync(publisher, path)).Data!["textSha256"]!.GetValue<string>();
        var key = await _api.PostAsync(publisher, "/api/v2/users/me/api-keys", new { purpose = "agent", kind = (int)Squid.Message.Enums.Account.ApiKeyKind.AiAgent });
        var agent = new DeliveryCaller(null, key.Data!["apiKey"]!.GetValue<string>());

        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Get, path)).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Get, $"{path}/events")).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Post, path, Agree(sha))).Status.ShouldBe(HttpStatusCode.Forbidden);
        (await _api.SendAsync(agent, Credential.ApiKey, 1, HttpMethod.Post, $"{path}/cancellation", new { })).Status.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ThoseWhoMayNotPublishHere_ReadNothing()
    {
        var publisher = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 1);
        var path = await PublishAndFailAsync(publisher);
        var viewer = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.ProjectViewer, 1);
        var elsewhere = await DeliverySeed.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, 2);

        foreach (var (caller, status) in new[] { (new DeliveryCaller("none", "none"), HttpStatusCode.Unauthorized), (viewer, HttpStatusCode.Forbidden), (elsewhere, HttpStatusCode.Forbidden) })
        {
            var read = await _api.GetAsync(caller, path);

            read.Status.ShouldBe(status, read.Raw);
            read.Raw.ShouldNotContain("refused key");
            (await _api.GetAsync(caller, $"{path}/events")).Status.ShouldBe(status);
        }
    }
}
