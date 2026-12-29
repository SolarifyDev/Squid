using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using Autofac;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.LiveEvents;
using Squid.E2ETests.Routing;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.LiveEvents;
using Xunit;

namespace Squid.E2ETests.LiveEvents;

/// <summary>
/// Fidelity: HIGH. A real agent runs deployments on one server while people follow them over HTTP on another one, over real Postgres and Redis (<see cref="LiveTaskE2EFixture{TTestClass}"/>). The reader merges the events the way
/// the contract asks a client to, and fails by itself on a line that comes twice or out of order.
/// </summary>
[Trait("Category", "E2E")]
public class LiveTaskStreamE2ETests : IClassFixture<LiveTaskE2EFixture<LiveTaskStreamE2ETests>>, IAsyncLifetime
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(60);

    private readonly LiveTaskE2EFixture<LiveTaskStreamE2ETests> _fixture;

    private RoutingCaller _person;

    public LiveTaskStreamE2ETests(LiveTaskE2EFixture<LiveTaskStreamE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync() => _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ADeployment_IsSeenAsItHappens_AndEndsAsTheReadsSay()
    {
        var secret = $"secret-{Guid.NewGuid():N}";
        var taskId = await _fixture.QueueDeploymentAsync($"for i in $(seq 1 40); do echo \"line $i\"; sleep 0.1; done; echo 'the password is #{{Live.Secret}}'; echo '##squid[publishResult port=\"{Base64("8080")}\" host=\"{Base64("10.0.0.5")}\"]'", needsApproval: true, secret: secret);

        await using var stream = await _fixture.FollowAsync(_person, taskId);
        var seen = stream.Reader;
        await seen.UntilAsync(r => r.State == TaskState.Pending, "the waiting task", Soon);

        await _fixture.RunDeploymentAsync(taskId);

        await seen.UntilAsync(r => r.State == TaskState.Paused && r.Items("interruptions").Any(IsPending), "the question to a person", Soon);
        await AnswerAsync(seen.Items("interruptions").Single()["id"]!.GetValue<int>());
        await seen.UntilAsync(r => r.Items("interruptions").All(i => !IsPending(i)), "its answer", Soon);

        // The job the answer queues; the API host of the tests has no job server.
        var run = _fixture.RunDeploymentAsync(taskId, resume: true);

        await seen.UntilAsync(r => r.Messages.Contains("line 1"), "the first line", Soon);
        seen.Messages.ShouldNotContain("line 40", "the script still runs when its first line is seen");
        seen.State.ShouldBe(TaskState.Executing);
        seen.Items("steps").Any(s => s["name"]!.GetValue<string>().Contains("Ship") && s["status"]!.GetValue<int>() == (int)DeploymentActivityLogNodeStatus.Running).ShouldBeTrue("its step is under way");

        await run;
        await seen.UntilDoneAsync(Soon);

        seen.Events[^1].ShouldBe(LiveEventNames.Finished);
        seen.State.ShouldBe(TaskState.Success);
        seen.Items("outputs").Single()["port"]!.GetValue<int>().ShouldBe(8080);
        seen.Messages.Any(m => m.Contains("the password is")).ShouldBeTrue("the line with the password is shown");
        seen.Frames.Any(f => f.Data.ToJsonString().Contains(secret)).ShouldBeFalse("but not the password");
        await ShouldAgreeWithTheReadsAsync(seen, taskId);
    }

    [Fact]
    public async Task AReaderWhoLosesItsConnection_GoesOnWhereItWas_OnWhicheverServer()
    {
        var taskId = await _fixture.QueueDeploymentAsync("for i in $(seq 1 60); do echo \"line $i\"; sleep 0.1; done");
        var run = _fixture.RunDeploymentAsync(taskId);

        var first = await _fixture.FollowAsync(_person, taskId, credential: Credential.ApiKey);
        await first.Reader.UntilAsync(r => r.Messages.Contains("line 1"), "the first line", Soon);
        await first.DisposeAsync();

        // The server the deployment runs on, which nobody had followed it on.
        using var leaving = new CancellationTokenSource();
        var second = LiveReader.Of(_fixture.LifetimeScope.Resolve<ILiveHub>().FollowAsync(LiveTopic.ServerTask(taskId), first.Reader.Cursor, null, leaving.Token));
        await second.UntilAsync(r => r.Lines.Count > 0, "a line more", Soon);
        await leaving.CancelAsync();
        await Should.ThrowAsync<OperationCanceledException>(second.Done);

        await run;
        await using var third = await _fixture.FollowAsync(_person, taskId, $"?after={second.Cursor}");
        await third.Reader.UntilDoneAsync(Soon);

        second.Frames[0].Data["resumed"]!.GetValue<bool>().ShouldBeTrue();
        third.Reader.Frames[0].Data["resumed"]!.GetValue<bool>().ShouldBeTrue();
        first.Reader.Sequences.Concat(second.Sequences).Concat(third.Reader.Sequences).ShouldBe(await LogAsync(taskId, line => line["sequenceNumber"]!.GetValue<long>()));
    }

    [Fact]
    public async Task WithRedisGone_NothingIsLost_AndChangesAreHeardAgainOnceItIsBack()
    {
        var taskId = await _fixture.QueueDeploymentAsync("for i in $(seq 1 80); do echo \"line $i\"; sleep 0.1; done");
        await using var stream = await _fixture.FollowAsync(_person, taskId);
        var run = _fixture.RunDeploymentAsync(taskId);
        await stream.Reader.UntilAsync(r => r.Messages.Contains("line 1"), "the first line", Soon);

        _fixture.RedisOfTheApi.Sever();

        try
        {
            await run;
            await stream.Reader.UntilDoneAsync(Soon);
            await ShouldAgreeWithTheReadsAsync(stream.Reader, taskId);
        }
        finally
        {
            _fixture.RedisOfTheApi.Restore();
        }

        (await SoonestSeenAsync()).ShouldBeLessThan(TimeSpan.FromSeconds(1), "only the other server's word brings a line that fast: on its own, this one looks every two seconds");
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("without a role")]
    [InlineData("of another space")]
    [InlineData("a task that is not there")]
    public async Task WhoMayNotReadTheTask_IsAnsweredTheSameByItsStream(string who)
    {
        var taskId = who == "a task that is not there" ? 987654 : await _fixture.QueueDeploymentAsync("true");
        var caller = who switch
        {
            "nobody" => new RoutingCaller("none", "none"),
            "without a role" => await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, []),
            "of another space" => await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 2),
            _ => _person
        };

        var read = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/tasks/{taskId}");
        var stream = await caller.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/tasks/{taskId}/events");

        read.Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
        (stream.Status, stream.Code).ShouldBe((read.Status, read.Code), stream.Raw);
    }

    // Answered as a page of the log answers it, not as a stream that breaks.
    [Theory]
    [InlineData("after", "afterSequenceNumber", "abc")]
    [InlineData("after", "afterSequenceNumber", "99999999999999999999")]
    [InlineData("tail", "take", "1.5")]
    public async Task ACursorThatIsNoNumber_IsRefused(string name, string nameInTheLog, string value)
    {
        var taskId = await _fixture.QueueDeploymentAsync("true");

        var log = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/tasks/{taskId}/logs?{nameInTheLog}={value}");
        var stream = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/tasks/{taskId}/events?{name}={value}");

        log.Status.ShouldBe(HttpStatusCode.BadRequest, log.Raw);
        (stream.Status, stream.Code).ShouldBe((log.Status, log.Code), stream.Raw);
    }

    // The state is the task as the task read answers it, and the lines and steps are those of the log pages and the details.
    private async Task ShouldAgreeWithTheReadsAsync(LiveReader seen, int taskId)
    {
        var details = (await GetAsync($"/api/v2/tasks/{taskId}/details?verbose=true")).AsObject();
        var task = (await GetAsync($"/api/v2/tasks/{taskId}")).AsObject();
        task.Remove("steps");

        seen.Task.ToJsonString().ShouldBe(task.ToJsonString());
        seen.Lines.Select(line => Without(line, "activityNodeId")).ShouldBe(await LogAsync(taskId, line => line.ToJsonString()));
        seen.Items("steps").Select(step => step.ToJsonString()).ShouldBe(NodesOf(details["activityLogs"]).OrderBy(node => node["id"]!.GetValue<long>()).Select(node => Without(node, "logElements", "children")));
        details["lastSequenceNumber"]!.GetValue<long>().ShouldBe(seen.Cursor!.Value);
    }

    private static IEnumerable<JsonObject> NodesOf(JsonNode nodes) => nodes!.AsArray().SelectMany(node => new[] { node!.AsObject() }.Concat(NodesOf(node["children"])));

    private static string Without(JsonObject source, params string[] names)
    {
        var copy = source.DeepClone().AsObject();

        foreach (var name in names) copy.Remove(name);

        return copy.ToJsonString();
    }

    private async Task<List<T>> LogAsync<T>(int taskId, Func<JsonNode, T> read) => (await GetAsync($"/api/v2/tasks/{taskId}/logs?take=1000"))["items"]!.AsArray().Select(read).ToList();

    private async Task<JsonNode> GetAsync(string path)
    {
        var answer = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Get, path);

        answer.Status.ShouldBe(HttpStatusCode.OK, answer.Raw);

        return answer.Data;
    }

    private async Task AnswerAsync(int interruptionId)
    {
        var taken = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/interruptions/{interruptionId}/responsibility", new { });
        var answered = await _person.SendAsync(_fixture.Client, Credential.Jwt, HttpMethod.Post, $"/api/v2/interruptions/{interruptionId}/submission", new { values = new { Result = "Proceed" } });

        taken.Status.ShouldBe(HttpStatusCode.OK, taken.Raw);
        answered.Status.ShouldBe(HttpStatusCode.OK, answered.Raw);
    }

    // The client finds Redis again in its own time, so lines are written on the other server until one is seen without delay, or for a minute.
    private async Task<TimeSpan> SoonestSeenAsync()
    {
        var taskId = await _fixture.QueueDeploymentAsync("true");
        var writer = _fixture.LifetimeScope.Resolve<IDeploymentLogWriter>();
        await using var stream = await _fixture.FollowAsync(_person, taskId);
        await stream.Reader.UntilAsync(r => r.Events.Count > 0, "the snapshot", Soon);

        var soonest = TimeSpan.MaxValue;

        for (var (line, clock) = (1, Stopwatch.StartNew()); soonest > TimeSpan.FromSeconds(1) && clock.Elapsed < TimeSpan.FromMinutes(1); line++)
        {
            await writer.AddLogAsync(taskId, line, ServerTaskLogCategory.Info, $"line {line}", "System");

            var delay = Stopwatch.StartNew();
            await stream.Reader.UntilAsync(r => r.Lines.Count == line, "the line written on the other server", Soon);

            if (delay.Elapsed < soonest) soonest = delay.Elapsed;
        }

        return soonest;
    }

    private static bool IsPending(JsonObject interruption) => interruption["isPending"]!.GetValue<bool>();

    private static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
}
