using System.Security.Claims;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Idempotency;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;

namespace Squid.IntegrationTests.Services.AiAgents;

/// <summary>
/// The AI-agent gate in the real Mediator pipe (space, authorization, unit of work, validation, gate, idempotency) against real Postgres, inside an
/// ambient HTTP request carrying an <c>Idempotency-Key</c>: an AI agent's human-only command (<see cref="ChangePasswordCommand"/>) is refused
/// before it writes anything or reserves its key, while a person (JWT session, User key, Bootstrap key) sends the same command as before, and
/// the agent's other commands still run and still honour the key.
/// </summary>
public class AgentGateIntegrationTests : IntegrationTestBase<AgentGateIntegrationTests>
{
    private const string OriginalPassword = "Original-Passw0rd";
    private const string NewPassword = "Replaced-Passw0rd";

    public AgentGateIntegrationTests() : base("AgentGate", "squid_it_agent_gate", Register)
    {
    }

    public enum Caller
    {
        Session,
        UserKey,
        BootstrapKey,
        AiAgentKey,
        AssistantEntryWithSession
    }

    [Theory]
    [InlineData(Caller.AiAgentKey)]
    [InlineData(Caller.AssistantEntryWithSession)]
    public async Task AiAgent_IsRefusedAHumanOnlyCommand_BeforeItWritesOrReservesItsKey(Caller caller)
    {
        var userId = await CreateUserAsync();
        var hashBefore = await PasswordHashAsync(userId);

        await Should.ThrowAsync<HumanOnlyOperationException>(() => SendAsync(Request(caller, userId), "agent-password", ChangeOwnPassword(userId)));

        (await PasswordHashAsync(userId)).ShouldBe(hashBefore);
        (await RecordsAsync()).ShouldBe(0L, "a refused call must not reserve its idempotency key");
    }

    // Idempotency gives back the key of any call that fails after reserving it, so only the store itself can show the gate runs first.
    [Fact]
    public async Task RefusedCall_NeverReachesIdempotency()
    {
        var userId = await CreateUserAsync();
        var idempotency = new Moq.Mock<IIdempotencyService>();

        await Should.ThrowAsync<HumanOnlyOperationException>(() => SendAsync<ChangePasswordCommand, ChangePasswordResponse>(Request(Caller.AiAgentKey, userId), "agent-password", ChangeOwnPassword(userId), b => b.RegisterInstance(idempotency.Object).As<IIdempotencyService>()));

        idempotency.Verify(i => i.BeginAsync(Moq.It.IsAny<object>(), Moq.It.IsAny<CancellationToken>()), Moq.Times.Never);
    }

    [Theory]
    [InlineData(Caller.Session)]
    [InlineData(Caller.UserKey)]
    [InlineData(Caller.BootstrapKey)]
    public async Task APerson_SendsTheHumanOnlyCommand_AsBefore_AndItsKeyIsHonoured(Caller caller)
    {
        var userId = await CreateUserAsync();
        var hashBefore = await PasswordHashAsync(userId);

        await SendAsync(Request(caller, userId), $"person-password-{caller}", ChangeOwnPassword(userId));

        (await PasswordHashAsync(userId)).ShouldNotBe(hashBefore);
        (await RecordsAsync()).ShouldBe(1L);
    }

    // Minting a key is High: an AI agent gets one only through a plan a person confirmed (AgentRiskGateIntegrationTests covers what it may send directly).
    [Fact]
    public async Task AiAgent_SendingAHighCommandDirectly_NeedsAPlan_AndReservesNoKey()
    {
        var userId = await CreateUserAsync();

        await Should.ThrowAsync<PlanRequiredException>(() => SendAsync(Request(Caller.AiAgentKey, userId), "agent-key", new CreateApiKeyCommand { Description = "agent" }));

        (await RecordsAsync()).ShouldBe(0L);
    }

    [Theory]
    [InlineData(Caller.Session)]
    [InlineData(Caller.UserKey)]
    public async Task APerson_StillSendsTheHighCommandDirectly_AndItsKeyIsHonoured(Caller caller)
    {
        var userId = await CreateUserAsync();

        var first = await SendAsync(Request(caller, userId), "person-key", new CreateApiKeyCommand { Description = "person" });
        var replayed = await SendAsync(Request(caller, userId), "person-key", new CreateApiKeyCommand { Description = "person" });

        first.Data.ApiKey.ShouldNotBeNullOrEmpty();
        replayed.Data.Id.ShouldBe(first.Data.Id);
        (await RecordsAsync()).ShouldBe(1L);
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-agent-gate-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }


    private static ChangePasswordCommand ChangeOwnPassword(int userId) => new() { UserId = userId, CurrentPassword = OriginalPassword, NewPassword = NewPassword };

    private async Task<int> CreateUserAsync()
    {
        var created = await Run<IAccountService, CreateUserResponseData>(accounts => accounts.CreateUserAsync(new CreateUserCommand { UserName = $"gate-{Guid.NewGuid():N}", Password = OriginalPassword }));

        return created.UserAccount.Id;
    }

    /// <summary>Sends <paramref name="message"/> through the real pipe in a scope of its own, inside <paramref name="http"/> carrying <paramref name="key"/>.</summary>
    private async Task<TResponse> SendAsync<TMessage, TResponse>(DefaultHttpContext http, string key, TMessage message, Action<ContainerBuilder> extraRegistration = null) where TMessage : class, ICommand where TResponse : class, IResponse
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();

        http.Request.Headers["Idempotency-Key"] = key;
        accessor.HttpContext = http;

        try
        {
            return await Run<IMediator, TResponse>(m => m.SendAsync<TMessage, TResponse>(message), extraRegistration);
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private Task<ChangePasswordResponse> SendAsync(DefaultHttpContext http, string key, ChangePasswordCommand command) => SendAsync<ChangePasswordCommand, ChangePasswordResponse>(http, key, command);

    private Task<CreateApiKeyResponse> SendAsync(DefaultHttpContext http, string key, CreateApiKeyCommand command) => SendAsync<CreateApiKeyCommand, CreateApiKeyResponse>(http, key, command);

    private static DefaultHttpContext Request(Caller caller, int userId) => caller switch
    {
        Caller.Session => new DefaultHttpContext { User = new ClaimsPrincipal(SessionIdentity(userId)) },
        Caller.UserKey => new DefaultHttpContext { User = new ClaimsPrincipal(KeyIdentity(userId, ApiKeyKind.User)) },
        Caller.BootstrapKey => new DefaultHttpContext { User = new ClaimsPrincipal(KeyIdentity(userId, ApiKeyKind.Bootstrap)) },
        Caller.AiAgentKey => new DefaultHttpContext { User = new ClaimsPrincipal(KeyIdentity(userId, ApiKeyKind.AiAgent)) },
        Caller.AssistantEntryWithSession => AssistantEntry(new DefaultHttpContext { User = new ClaimsPrincipal(SessionIdentity(userId)) }),
        _ => throw new ArgumentOutOfRangeException(nameof(caller))
    };

    private static ClaimsIdentity SessionIdentity(int userId) => new([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType);

    private static ClaimsIdentity KeyIdentity(int userId, ApiKeyKind kind) => new([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, "701"), new Claim(SquidClaimTypes.ApiKeyKind, kind.ToString())], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private static DefaultHttpContext AssistantEntry(DefaultHttpContext context)
    {
        context.Features.Set<IAiAgentEntryFeature>(new AssistantFeature());

        return context;
    }

    private sealed class AssistantFeature : IAiAgentEntryFeature
    {
        public CallerOrigin Origin => CallerOrigin.Assistant;
    }

    private Task<string> PasswordHashAsync(int userId) => ScalarAsync<string>($"SELECT password_hash FROM user_account WHERE id = {userId}");

    private Task<long> RecordsAsync() => ScalarAsync<long>("SELECT count(*) FROM idempotency_record");

    private Task<T> ScalarAsync<T>(string sql) => Run<SquidDbContext, T>(async context =>
    {
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(sql, connection);

        return (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T));
    });
}
