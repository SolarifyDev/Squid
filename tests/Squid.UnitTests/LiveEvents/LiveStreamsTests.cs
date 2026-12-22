using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Channels;
using Mediator.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Squid.Api.LiveEvents;
using Squid.Api.LiveEvents.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Settings.LiveEvents;
using Squid.Message.Enums;
using Squid.Message.Models.LiveEvents;

namespace Squid.UnitTests.LiveEvents;

/// <summary>An open stream from its first question to its last event, over the framework's own sign-in with a scheme of the test's: who may follow, for how long, and what is said when it ends.</summary>
public class LiveStreamsTests : IDisposable
{
    private static readonly LiveTopic Topic = LiveTopic.ServerTask(7);

    private readonly FakeConnection _connection = new();
    private readonly FakeHub _hub = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly LiveEventSetting _setting = new() { AccessCheckMilliseconds = 40, StreamsPerPerson = 1 };
    private readonly LiveStreamPlaces _places;
    private readonly ServiceProvider _services;
    private readonly List<string> _callers = [];
    private Func<Exception> _refusal = () => null;

    public LiveStreamsTests()
    {
        var services = new ServiceCollection();

        services.AddLogging();
        services.AddHttpContextAccessor();
        services.AddScoped(_ => Mock.Of<IMediator>());
        services.AddAuthentication("Test").AddScheme<AuthenticationSchemeOptions, HeaderSignIn>("Test", _ => { });
        services.AddAuthorization(options => options.DefaultPolicy = new AuthorizationPolicyBuilder("Test").RequireAuthenticatedUser().Build());
        services.AddSingleton<LiveStreamAccess>();

        _services = services.BuildServiceProvider();
        _places = new LiveStreamPlaces(_setting);
        _connection.Http.Request.Headers["X-Test-User"] = "ann";
    }

    [Fact]
    public async Task TheWork_IsFollowedToItsEnd()
    {
        var answering = AnswerAsync();

        _hub.Tell("snapshot", 3);
        (await _connection.NextAsync()).ShouldBe("id: 3\nevent: snapshot\ndata: {}");

        _hub.Tell("finished", 4);
        _hub.End();
        await answering.WaitAsync(FakeConnection.Patience);

        (await _connection.RestAsync()).ShouldBe("id: 4\nevent: finished\ndata: {}\n\n", "a stream that reached the end of the work needs no reason");
        _places.Take(1).ShouldNotBeNull("its place is free again");
    }

    [Fact]
    public async Task WhoMayNotRead_IsAnsweredAsAnyRead_AndNothingIsOpened()
    {
        _refusal = () => new ServerTaskNotFoundException(7);

        await Should.ThrowAsync<ServerTaskNotFoundException>(() => AnswerAsync().WaitAsync(FakeConnection.Patience));

        _connection.Http.Response.ContentType.ShouldBeNull("the refusal is an ordinary answer, not a stream");
        _hub.Followed.ShouldBeEmpty();
        _places.Take(1).ShouldNotBeNull();
    }

    public static TheoryData<Exception, string> LaterRefusals() => new()
    {
        { new PermissionDeniedException(Permission.TaskView, "the role was taken away"), LiveEndReasons.Access },
        { new UnauthorizedAccessException(), LiveEndReasons.Access },
        { new ServerTaskNotFoundException(7), LiveEndReasons.Access },
        { new TimeoutException("the database did not answer"), LiveEndReasons.Reconnect }
    };

    [Theory]
    [MemberData(nameof(LaterRefusals))]
    public async Task WhoMayNoLongerRead_IsToldSo_AndTheStreamCloses(Exception refusal, string reason)
    {
        var answering = AnswerAsync();
        _hub.Tell("snapshot", 3);
        await _connection.NextAsync();

        _refusal = () => refusal;
        await answering.WaitAsync(FakeConnection.Patience);

        (await _connection.RestAsync()).ShouldBe($"event: ended\ndata: {{\"reason\":\"{reason}\"}}\n\n");
        _hub.IsClosed.ShouldBeTrue();
    }

    [Fact]
    public async Task ASignInThatEnds_EndsTheStream()
    {
        var answering = AnswerAsync();
        _hub.Tell("snapshot", 3);
        await _connection.NextAsync();

        HeaderSignIn.Ended.Add("bob");
        _connection.Http.Request.Headers["X-Test-User"] = "bob";
        await answering.WaitAsync(FakeConnection.Patience);

        (await _connection.RestAsync()).ShouldBe("event: ended\ndata: {\"reason\":\"access\"}\n\n");
    }

    [Fact]
    public async Task EveryQuestion_IsAskedAsTheCaller_WithoutTouchingTheRequestItself()
    {
        var accessor = _services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = _connection.Http;
        var answering = AnswerAsync();
        _hub.Tell("snapshot", 3);
        await _connection.NextAsync();

        await UntilAsync(() => Callers().Count >= 3);
        accessor.HttpContext.ShouldBeSameAs(_connection.Http);
        _hub.End();
        await answering.WaitAsync(FakeConnection.Patience);

        Callers().ShouldAllBe(name => name == "ann");
    }

    [Fact]
    public async Task WhenThisServerStops_TheReaderIsAskedToComeBack_AtOnce()
    {
        _setting.AccessCheckMilliseconds = 600_000;
        var answering = AnswerAsync();
        _hub.Tell("snapshot", 3);
        await _connection.NextAsync();

        await _stopping.CancelAsync();
        await answering.WaitAsync(FakeConnection.Patience);

        (await _connection.RestAsync()).ShouldBe("event: ended\ndata: {\"reason\":\"reconnect\"}\n\n");
    }

    [Fact]
    public async Task WhenTheWorkCannotBeFollowedAnyMore_TheReaderIsAskedToComeBack()
    {
        var answering = AnswerAsync();
        _hub.Tell("snapshot", 3);
        await _connection.NextAsync();

        _hub.Break(new TimeoutException("the database did not answer"));
        await answering.WaitAsync(FakeConnection.Patience);

        (await _connection.RestAsync()).ShouldBe("event: ended\ndata: {\"reason\":\"reconnect\"}\n\n");
    }

    [Fact]
    public async Task WhenTheClientLeaves_NothingMoreIsWritten_AndItsPlaceIsFree()
    {
        var answering = AnswerAsync();
        _hub.Tell("snapshot", 3);
        await _connection.NextAsync();

        _connection.Leave();
        await answering.WaitAsync(FakeConnection.Patience);

        (await _connection.RestAsync()).ShouldBeEmpty();
        _hub.IsClosed.ShouldBeTrue();
        _places.Take(1).ShouldNotBeNull();
    }

    [Fact]
    public async Task OnePerson_CannotTakeEveryPlace()
    {
        _places.Take(1);

        await Should.ThrowAsync<LiveStreamLimitReachedException>(() => AnswerAsync().WaitAsync(FakeConnection.Patience));

        _connection.Http.Response.ContentType.ShouldBeNull();
    }

    [Theory]
    [InlineData(null, null, 200)]
    [InlineData(null, 50, 50)]
    [InlineData(5L, null, null)]
    [InlineData(5L, 50, 50)]
    public async Task ACursor_AsksForEveryLineAfterIt_AndAFirstLookForTheLastOnes(long? after, int? tail, int? expectedTail)
    {
        _hub.End();

        await AnswerAsync(new LiveStreamQuery { After = after, Tail = tail }).WaitAsync(FakeConnection.Patience);

        _hub.Followed.ShouldBe([(Topic, after, expectedTail)]);
    }

    private Task AnswerAsync() => AnswerAsync(new LiveStreamQuery());

    private Task AnswerAsync(LiveStreamQuery query) => new LiveStreams(_hub, _services.GetRequiredService<LiveStreamAccess>(), _places, Mock.Of<ICurrentUser>(u => u.Id == 1), _setting, Mock.Of<IHostApplicationLifetime>(l => l.ApplicationStopping == _stopping.Token)).AnswerAsync(_connection.Http, Topic, query, ReadAsync);

    private Task ReadAsync(IMediator mediator, CancellationToken ct)
    {
        lock (_callers) _callers.Add(_services.GetRequiredService<IHttpContextAccessor>().HttpContext!.User.Identity!.Name);

        return _refusal() is { } refusal ? Task.FromException(refusal) : Task.CompletedTask;
    }

    private List<string> Callers()
    {
        lock (_callers) return _callers.ToList();
    }

    private static async Task UntilAsync(Func<bool> holds)
    {
        using var limit = new CancellationTokenSource(FakeConnection.Patience);

        while (!holds()) await Task.Delay(5, limit.Token);
    }

    public void Dispose()
    {
        _services.Dispose();
        _connection.Dispose();
        _stopping.Dispose();
    }

    private sealed class FakeHub : ILiveHub
    {
        private readonly Channel<LiveEvent> _events = Channel.CreateUnbounded<LiveEvent>();

        public List<(LiveTopic Topic, long? After, int? Tail)> Followed { get; } = [];

        public bool IsClosed { get; private set; }

        public void Tell(string name, long cursor) => _events.Writer.TryWrite(new LiveEvent(name, cursor, Encoding.UTF8.GetBytes("{}")));

        public void End() => _events.Writer.TryComplete();

        public void Break(Exception exception) => _events.Writer.TryComplete(exception);

        public async IAsyncEnumerable<LiveEvent> FollowAsync(LiveTopic topic, long? after, int? tail, [EnumeratorCancellation] CancellationToken ct)
        {
            Followed.Add((topic, after, tail));

            try
            {
                await foreach (var ev in _events.Reader.ReadAllAsync(ct)) yield return ev;
            }
            finally
            {
                IsClosed = true;
            }
        }
    }

    // Signs in whoever the request names, unless that sign-in has ended.
    private sealed class HeaderSignIn(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public static readonly HashSet<string> Ended = [];

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var name = Request.Headers["X-Test-User"].ToString();

            if (Ended.Contains(name)) return Task.FromResult(AuthenticateResult.Fail("ended"));

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name)], Scheme.Name)), Scheme.Name)));
        }
    }
}
