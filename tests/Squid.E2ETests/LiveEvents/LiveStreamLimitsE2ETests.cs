using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Shouldly;
using Squid.Api.LiveEvents.Exceptions;
using Squid.Core.Persistence;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.E2ETests.Routing.Feeds;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.LiveEvents;
using Xunit;
using static Squid.E2ETests.Assistant.AssistantTestSupport;

namespace Squid.E2ETests.LiveEvents;

/// <summary>Fidelity: HIGH. What ends or limits a stream over HTTP, on real Kestrel, Postgres and Redis: the reader's access is taken away, it stops reading, it opens too many.</summary>
[Trait("Category", "E2E")]
public class LiveStreamLimitsE2ETests : IClassFixture<LiveStreamLimitsE2ETests.Host>, IAsyncLifetime
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(60);

    private readonly Host _fixture;

    private RoutingCaller _administrator;
    private RoutingCaller _person;
    private int _taskId;

    public LiveStreamLimitsE2ETests(Host fixture)
    {
        _fixture = fixture;
    }

    public sealed class Host : LiveTaskE2EFixture<LiveStreamLimitsE2ETests>
    {
        // No keep-alives within a test: what arrives was sent for another reason.
        protected override Dictionary<string, string> LiveEvents => new() { ["AccessCheckMilliseconds"] = "500", ["StreamsPerPerson"] = "3", ["ViewerQueueKilobytes"] = "300", ["KeepAliveMilliseconds"] = "600000" };
    }

    public async Task InitializeAsync()
    {
        _administrator = await PackageCallers.AdministratorAsync(_fixture);
        _person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        _taskId = await _fixture.QueueDeploymentAsync("true");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData("the account is disabled", Credential.Jwt)]
    [InlineData("the password is reset", Credential.Jwt)]
    [InlineData("the role is taken away", Credential.Jwt)]
    [InlineData("the key is deleted", Credential.ApiKey)]
    public async Task WhenTheReaderMayNoLongerReadTheTask_ItsStreamSaysSoAndCloses(string what, Credential credential)
    {
        await using var others = await _fixture.FollowAsync(_administrator, _taskId);
        await using var stream = await _fixture.FollowAsync(_person, _taskId, credential: credential);
        await stream.Reader.UntilAsync(r => r.Events.Count > 0, "the snapshot", Soon);

        await TakeAwayAsync(what);
        await stream.Reader.UntilDoneAsync(Soon);

        stream.Reader.Events[^1].ShouldBe(LiveEventNames.Ended);
        stream.Reader.Frames[^1].Data["reason"]!.GetValue<string>().ShouldBe(LiveEndReasons.Access);
        (await _person.SendAsync(_fixture.Client, credential, HttpMethod.Get, $"/api/v2/tasks/{_taskId}")).Status.ShouldBeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
        others.Reader.Done.IsCompleted.ShouldBeFalse("whoever still may goes on");
    }

    [Fact]
    public async Task AReaderWhoStopsReading_StillGetsEveryLineOnce_FromANewSnapshot()
    {
        // 40 batches of 10 lines of 20 KB. The client takes a few KB and then nothing, so what the connection holds is soon full and more than two batches wait.
        var mayRead = new TaskCompletionSource();
        using var slowly = new HttpClient(new SocketsHttpHandler { ConnectCallback = SmallWindowAsync }) { BaseAddress = _fixture.BaseAddress };
        await using var slow = await LiveHttpStream.OpenAsync(slowly, LiveHttpStream.Request(_person, _taskId, "?after=0"), mayRead.Task);
        await using var quick = await _fixture.FollowAsync(_administrator, _taskId, "?after=0");

        await WriteLinesAsync(batches: 40, linesPerBatch: 10, text: new string('x', 20_000));
        await quick.Reader.UntilAsync(r => r.Lines.Count == 400, "every line, while the other reader takes none", Soon);

        mayRead.SetResult();
        await slow.Reader.UntilAsync(r => r.Lines.Count == 400, "every line", Soon);

        slow.Reader.Sequences.ShouldBe(Enumerable.Range(1, 400).Select(i => (long)i));
        slow.Reader.Events.Count(e => e == LiveEventNames.Snapshot).ShouldBeGreaterThan(1, "it was let go and given a new snapshot, instead of being kept in memory");
    }

    [Fact]
    public async Task OnePerson_MayHaveOnlySoManyStreams_AndAnotherStillHasTheirs()
    {
        var streams = new List<LiveHttpStream>();
        for (var i = 0; i < 3; i++) streams.Add(await _fixture.FollowAsync(_person, _taskId));

        using var request = LiveHttpStream.Request(_person, _taskId);
        using var refused = await _fixture.Client.SendAsync(request);
        var body = JsonNode.Parse(await refused.Content.ReadAsStringAsync());

        refused.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        refused.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(30));
        body!["errorKind"]!.GetValue<string>().ShouldBe(LiveStreamLimitReachedException.ErrorKind);
        await using (await _fixture.FollowAsync(_administrator, _taskId)) { }

        foreach (var stream in streams) await stream.DisposeAsync();
        await UntilAsync(async () => { await using var again = await _fixture.FollowAsync(_person, _taskId); });
    }

    [Fact]
    public async Task AStream_IsOpen_BeforeTheDatabaseGaveItsFirstEvent_AndMeantToBePassedOnAtOnce()
    {
        LiveHttpStream stream;

        // The snapshot reads this table; the check of who asks does not.
        await using (await LockAsync("deployment_interruption"))
        {
            stream = await _fixture.FollowAsync(_person, _taskId);

            stream.Headers.CacheControl!.NoCache.ShouldBeTrue();
            stream.Headers.GetValues("X-Accel-Buffering").ShouldBe(["no"]);
            stream.Reader.Events.ShouldBeEmpty();
        }

        await using (stream) await stream.Reader.UntilAsync(r => r.Events.Count > 0, "the snapshot", Soon);
    }

    private async Task TakeAwayAsync(string what)
    {
        var userId = UserIdOf(_person);

        if (what == "the account is disabled") await ShouldSucceedAsync(HttpMethod.Put, $"/api/v2/users/{userId}/status", new { isDisabled = true });
        if (what == "the password is reset") await ShouldSucceedAsync(HttpMethod.Post, $"/api/v2/users/{userId}/password", new { userId, newPassword = "given-by-admin" });
        if (what == "the role is taken away") await ShouldSucceedAsync(HttpMethod.Delete, $"/api/v2/teams/{await ScalarAsync(_fixture, $"SELECT id FROM team WHERE name = 'routing-e2e-team-{userId}-1'")}/members/{userId}");
        if (what == "the key is deleted") await ShouldSucceedAsync(HttpMethod.Delete, $"/api/v2/users/{userId}/api-keys/{await ScalarAsync(_fixture, $"SELECT id FROM user_account_api_key WHERE user_account_id = {userId}")}");
    }

    private async Task ShouldSucceedAsync(HttpMethod method, string path, object body = null)
    {
        var answer = await _administrator.SendAsync(_fixture.Client, Credential.Jwt, method, path, body);

        ((int)answer.Status).ShouldBeInRange(200, 299, answer.Raw);
    }

    private async Task WriteLinesAsync(int batches, int linesPerBatch, string text)
    {
        var writer = _fixture.LifetimeScope.Resolve<IDeploymentLogWriter>();

        for (var batch = 0; batch < batches; batch++)
        {
            for (var line = 1; line <= linesPerBatch; line++) await writer.AddLogAsync(_taskId, batch * linesPerBatch + line, ServerTaskLogCategory.Info, text, "System");

            await Task.Delay(120);
        }
    }

    /// <summary>Nobody reads <paramref name="table"/> until what this returns is disposed.</summary>
    private Task<NpgsqlConnection> LockAsync(string table) => _fixture.Run<SquidDbContext, NpgsqlConnection>(async db =>
    {
        var connection = new NpgsqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"BEGIN; LOCK TABLE {table} IN ACCESS EXCLUSIVE MODE", connection);
        await command.ExecuteNonQueryAsync();

        return connection;
    });

    private static async ValueTask<Stream> SmallWindowAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { ReceiveBufferSize = 8 * 1024 };

        await socket.ConnectAsync(context.DnsEndPoint, ct);

        return new NetworkStream(socket, ownsSocket: true);
    }

    // The server notices that a client left a moment after it did.
    private static async Task UntilAsync(Func<Task> succeeds)
    {
        for (var clock = System.Diagnostics.Stopwatch.StartNew(); ; await Task.Delay(100))
        {
            try
            {
                await succeeds();

                return;
            }
            catch (ShouldAssertException) when (clock.Elapsed < Soon)
            {
            }
        }
    }
}
