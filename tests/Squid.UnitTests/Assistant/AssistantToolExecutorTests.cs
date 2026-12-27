using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using Autofac;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Protocol;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Exceptions;
using Squid.Api.Mcp;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Identity;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Assistant;
using Squid.UnitTests.Mcp;

namespace Squid.UnitTests.Assistant;

/// <summary>
/// The executor over a real Autofac root, the real principal factory and a stand-in invoker that records what the ambient request looks like while the tool runs:
/// the identity is the call's user on a request of the assistant's origin, the caller's own request is never visible inside nor touched after, a call refused
/// runs nothing, and two calls at once never see each other's user.
/// </summary>
public class AssistantToolExecutorTests
{
    private readonly McpTestHost _host = new();
    private readonly HttpContextAccessor _accessor = new();
    private readonly List<Seen> _seen = [];
    private readonly object _lock = new();

    private IContainer _root;

    public AssistantToolExecutorTests()
    {
        // The test host's own accessor shares the ambient slot (it is static): start with no request outside, as a background caller has.
        _accessor.HttpContext = null;
    }
    private Func<Task> _beforeAnswer = () => Task.CompletedTask;

    private sealed record Seen(int? UserId, string AuthType, CallerOrigin Origin, bool Interactive, string SpaceHeader, Dictionary<string, JsonElement> Arguments, string Tool, bool ServicesAreTheCallsOwn);

    private AssistantToolExecutor Executor()
    {
        var builder = new ContainerBuilder();

        builder.RegisterInstance(_accessor).As<IHttpContextAccessor>();
        builder.RegisterInstance(_host.Catalog);
        builder.RegisterInstance(Repository()).As<IRepository>();
        builder.RegisterType<AssistantPrincipalFactory>().As<IAssistantPrincipalFactory>().InstancePerLifetimeScope();
        builder.Register<IMcpToolInvoker>(_ => new RecordingInvoker(this)).InstancePerLifetimeScope();

        _root = builder.Build();

        return new AssistantToolExecutor(_root, _accessor, _host.Catalog);
    }

    private static IRepository Repository()
    {
        var users = new List<UserAccount> { new() { Id = 5, UserName = "alice" }, new() { Id = 6, UserName = "bob" }, new() { Id = 7, UserName = "off", IsDisabled = true }, new() { Id = CurrentUsers.InternalUser.Id, UserName = CurrentUsers.InternalUser.Name, IsSystem = true } };
        var repository = new Mock<IRepository>();

        repository.Setup(r => r.QueryNoTracking<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>())).Returns((Expression<Func<UserAccount, bool>> predicate) => users.AsQueryable().Where(predicate).BuildMock());

        return repository.Object;
    }

    private static AssistantToolCall Call(int userId = 5, int spaceId = 3, string tool = McpTools.ListProjects, string json = "{}") => new(userId, spaceId, tool, json);

    [Fact]
    public async Task ThePipeline_SeesTheCallsUser_OnAnAssistantRequest_NeverAnInteractiveSession()
    {
        var result = await Executor().ExecuteAsync(Call(5, 3, McpTools.ListProjects, "{\"keyword\":\"a\",\"spaceId\":99}"), CancellationToken.None);

        var seen = _seen.ShouldHaveSingleItem();

        seen.UserId.ShouldBe(5);
        seen.AuthType.ShouldBe(AuthenticationSchemeConstants.AssistantAuthenticationType);
        seen.Origin.ShouldBe(CallerOrigin.Assistant);
        seen.Interactive.ShouldBeFalse();
        seen.SpaceHeader.ShouldBe("3");
        seen.Tool.ShouldBe(McpTools.ListProjects);
        seen.Arguments["spaceId"].GetInt32().ShouldBe(3, "the space the model wrote is overridden");
        seen.Arguments["keyword"].GetString().ShouldBe("a");
        seen.ServicesAreTheCallsOwn.ShouldBeTrue();
        result.IsError.ShouldBeFalse();
    }

    [Fact]
    public async Task TheResult_CarriesTheTextTheErrorFlagAndTheStructuredContent()
    {
        var result = await Executor().ExecuteAsync(Call(), CancellationToken.None);

        result.Text.ShouldBe("answer for 5\nsecond block");
        result.IsError.ShouldBeFalse();
        result.StructuredJson.ShouldBe("{\"data\":1}");
    }

    [Fact]
    public async Task AToolsErrorResult_IsAResult_NotAnException()
    {
        var result = await Executor().ExecuteAsync(Call(json: "{\"fail\":true}"), CancellationToken.None);

        result.IsError.ShouldBeTrue();
    }

    [Fact]
    public async Task AnUnknownTool_IsRefused_AndRunsNothing()
    {
        await Should.ThrowAsync<AssistantToolUnknownException>(() => Executor().ExecuteAsync(Call(tool: "squid_nope"), CancellationToken.None));

        _seen.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(McpTools.PreparePackageUpload)]
    [InlineData(McpTools.PrepareAppUpload)]
    public async Task AToolThatChangesState_IsRefused_AndRunsNothing(string tool)
    {
        await Should.ThrowAsync<AssistantToolNotAllowedException>(() => Executor().ExecuteAsync(Call(tool: tool), CancellationToken.None));

        _seen.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public async Task ASpaceThatIsNotOne_IsRefused(int spaceId)
    {
        await Should.ThrowAsync<AssistantSpaceIdInvalidException>(() => Executor().ExecuteAsync(Call(spaceId: spaceId), CancellationToken.None));

        _seen.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(0, typeof(AssistantUserIdInvalidException))]
    [InlineData(-1, typeof(AssistantUserIdInvalidException))]
    [InlineData(999, typeof(AssistantUserNotFoundException))]
    [InlineData(7, typeof(AssistantUserDisabledException))]
    [InlineData(CurrentUsers.InternalUser.Id, typeof(AssistantUserNotAPersonException))]
    public async Task AUserWhoCannotBeActedAs_IsRefused_NeverFallingBackToTheInternalUser(int userId, Type expected)
    {
        var thrown = await Should.ThrowAsync<Exception>(() => Executor().ExecuteAsync(Call(userId: userId), CancellationToken.None));

        thrown.ShouldBeOfType(expected);
        _seen.ShouldBeEmpty();
        _accessor.HttpContext.ShouldBeNull();
    }

    [Fact]
    public async Task TheCallersOwnRequest_IsNotVisibleInside_AndIsTheSameAfter()
    {
        var outer = new DefaultHttpContext();

        _accessor.HttpContext = outer;

        await Executor().ExecuteAsync(Call(), CancellationToken.None);

        _seen.ShouldHaveSingleItem().AuthType.ShouldBe(AuthenticationSchemeConstants.AssistantAuthenticationType);
        _accessor.HttpContext.ShouldBeSameAs(outer);
    }

    [Fact]
    public async Task WithNoRequestOutside_NoneIsLeftBehind()
    {
        _accessor.HttpContext = null;

        await Executor().ExecuteAsync(Call(), CancellationToken.None);

        _accessor.HttpContext.ShouldBeNull();
    }

    [Fact]
    public async Task ARequestLeftBehindByAFailedTool_NeverSurvivesTheCall()
    {
        await Should.ThrowAsync<InvalidOperationException>(() => Executor().ExecuteAsync(Call(json: "{\"throw\":true}"), CancellationToken.None));

        _accessor.HttpContext.ShouldBeNull();
    }

    [Fact]
    public async Task TwoCallsAtOnce_ForTwoUsers_NeverSeeEachOthersIdentity()
    {
        var executor = Executor();

        _beforeAnswer = async () =>
        {
            await Task.Yield();
            await Task.Delay(Random.Shared.Next(1, 8));
        };

        var calls = Enumerable.Range(0, 60).Select(i => executor.ExecuteAsync(Call(userId: i % 2 == 0 ? 5 : 6, spaceId: 3 + i % 2), CancellationToken.None)).ToList();
        var results = await Task.WhenAll(calls);

        for (var i = 0; i < results.Length; i++) results[i].Text.ShouldStartWith($"answer for {(i % 2 == 0 ? 5 : 6)}");
        _seen.Count.ShouldBe(60);
        _seen.Count(s => s.UserId == 5).ShouldBe(30);
        _seen.Where(s => s.UserId == 5).ShouldAllBe(s => s.SpaceHeader == "3");
        _seen.Where(s => s.UserId == 6).ShouldAllBe(s => s.SpaceHeader == "4");
    }

    private sealed class RecordingInvoker(AssistantToolExecutorTests test) : IMcpToolInvoker
    {
        public async Task<CallToolResult> InvokeAsync(McpTool tool, McpToolRequest request, CancellationToken ct)
        {
            await test._beforeAnswer().ConfigureAwait(false);

            var context = test._accessor.HttpContext;
            var identity = context.User.Identity as ClaimsIdentity;
            var userId = int.Parse(context.User.FindFirst(ClaimTypes.NameIdentifier).Value);

            lock (test._lock) test._seen.Add(new Seen(new ApiUser(test._accessor).Id, identity.AuthenticationType, HttpCallerOriginAccessor.Resolve(context), HttpCallerOriginAccessor.IsInteractive(context), context.Request.Headers["X-Space-Id"].ToString(), new Dictionary<string, JsonElement>(request.Arguments), tool.Definition.Name, context.RequestServices != null));

            if (request.Arguments.ContainsKey("throw")) throw new InvalidOperationException("tool failed");

            var failed = request.Arguments.ContainsKey("fail");

            return new CallToolResult { Content = [new TextContentBlock { Text = $"answer for {userId}" }, new TextContentBlock { Text = "second block" }], StructuredContent = JsonSerializer.SerializeToElement(new { data = 1 }), IsError = failed };
        }
    }
}
