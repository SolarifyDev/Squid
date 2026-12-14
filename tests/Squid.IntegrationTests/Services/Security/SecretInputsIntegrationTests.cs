using System.Security.Claims;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Deployments.ExternalFeed;
using Squid.Message.Requests.Plans;
using Squid.Message.Constants;

namespace Squid.IntegrationTests.Services.Security;

/// <summary>
/// The secret inputs of a certificate and a feed against real Postgres, through the real Mediator pipe (space, authorization, unit of work,
/// validation, idempotency) and the real plan service: an idempotent create stores and replays its answer without either secret, and a plan
/// that changes a feed's password lists the change as set without its value.
/// </summary>
public class SecretInputsIntegrationTests : IntegrationTestBase<SecretInputsIntegrationTests>
{
    private const int UserId = 7310;

    private const string FeedPassword = "feed-password-never-stored";
    private const string NewFeedPassword = "new-feed-password-never-shown";
    private const string PfxPassword = "pfx-password-never-stored";

    private static readonly RecordingCacheManager Cache = new();

    public SecretInputsIntegrationTests() : base("SecretInputs", "squid_it_secret_inputs", Register)
    {
    }

    [Fact]
    public async Task IdempotentCreates_OfAFeedAndACertificate_StoreNeitherSecret_AndReplay()
    {
        await GrantAsync();

        var certificateData = Convert.ToBase64String(SelfSignedPfx(PfxPassword));

        var feed = await SendAsync<CreateExternalFeedCommand, CreateExternalFeedResponse>(NewFeed("idempotent-feed"), "feed-create");
        var feedReplay = await SendAsync<CreateExternalFeedCommand, CreateExternalFeedResponse>(NewFeed("idempotent-feed"), "feed-create");
        var certificate = await SendAsync<CreateCertificateCommand, CreateCertificateResponse>(NewCertificate(certificateData), "certificate-create");
        var certificateReplay = await SendAsync<CreateCertificateCommand, CreateCertificateResponse>(NewCertificate(certificateData), "certificate-create");

        feedReplay.Data.ExternalFeed.Id.ShouldBe(feed.Data.ExternalFeed.Id);
        certificateReplay.Data.Certificate.Id.ShouldBe(certificate.Data.Certificate.Id);
        (await ScalarAsync("SELECT count(*) FROM idempotency_record WHERE status = 2")).ShouldBe(2L, "both creates completed under their keys");

        foreach (var secret in new[] { FeedPassword, PfxPassword, certificateData[^64..] })
            (await ScalarAsync("SELECT count(*) FROM idempotency_record r WHERE position(@p in r::text) > 0", secret)).ShouldBe(0L, "an idempotency record keeps a keyed hash of the request and the answer without its secrets");
    }

    [Fact]
    public async Task APlanChangingAFeedPassword_ListsItAsSet_WithoutTheValue()
    {
        await GrantAsync();

        var feed = await SendAsync<CreateExternalFeedCommand, CreateExternalFeedResponse>(NewFeed("planned-feed"), null);
        var update = new UpdateExternalFeedCommand { Id = feed.Data.ExternalFeed.Id, SpaceId = 1, FeedType = "Docker", FeedUri = feed.Data.ExternalFeed.FeedUri, Name = feed.Data.ExternalFeed.Name, Slug = feed.Data.ExternalFeed.Slug, Username = "robot", PasswordNewValue = NewFeedPassword };
        var binder = new FixtureBinder(new BoundOperation(update, "PUT", typeof(UpdateExternalFeedResponse), ["Id"], [], new BoundOperation(new GetExternalFeedRequest { Id = update.Id, SpaceId = 1 }, "GET", typeof(GetExternalFeedResponse), ["Id"], [])));

        var plan = await PreviewAsync(binder);

        var change = plan.Operations.ShouldHaveSingleItem().Diff.Changes.SingleOrDefault(c => c.Path == "/passwordNewValue");
        change.ShouldNotBeNull("a sent password is listed as set");
        (change.IsSecret, change.Current, change.Requested).ShouldBe((true, (JsonElement?)null, (JsonElement?)null));
        JsonSerializer.Serialize(plan).ShouldNotContain(NewFeedPassword);
    }

    // ── Messages ────────────────────────────────────────────────────────────

    private static CreateExternalFeedCommand NewFeed(string name) => new() { SpaceId = 1, FeedType = "Docker", FeedUri = "https://registry.example.test", Name = name, Slug = name, Username = "robot", Password = FeedPassword };

    private static CreateCertificateCommand NewCertificate(string certificateData) => new() { SpaceId = 1, Name = "secret-inputs-certificate", CertificateData = certificateData, Password = PfxPassword };

    private static byte[] SelfSignedPfx(string password)
    {
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=Secret Inputs", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));

        return certificate.Export(X509ContentType.Pfx, password);
    }

    // ── Drivers ─────────────────────────────────────────────────────────────

    private Task<TResponse> SendAsync<TCommand, TResponse>(TCommand command, string idempotencyKey) where TCommand : class, ICommand where TResponse : class, IResponse => AsCallerAsync(idempotencyKey, null, () => Run<IMediator, TResponse>(m => m.SendAsync<TCommand, TResponse>(command), builder => AsCaller(builder, null)));

    private Task<PlanDto> PreviewAsync(FixtureBinder binder) => AsCallerAsync(null, binder, async () =>
    {
        var request = new CreatePlanRequest { SpaceId = 1, Operations = [new PlanOperationDto { Ref = "update", OperationId = "update" }] };
        var response = await Run<IMediator, CreatePlanResponse>(m => m.RequestAsync<CreatePlanRequest, CreatePlanResponse>(request), builder => AsCaller(builder, binder));

        return response.Data;
    });

    private async Task<T> AsCallerAsync<T>(string idempotencyKey, FixtureBinder binder, Func<Task<T>> action)
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType)) };

        if (idempotencyKey != null) http.Request.Headers["Idempotency-Key"] = idempotencyKey;

        accessor.HttpContext = http;

        try
        {
            return await action();
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static void AsCaller(ContainerBuilder builder, FixtureBinder binder)
    {
        builder.RegisterInstance<ICurrentUser>(new Caller()).SingleInstance();

        if (binder != null) builder.RegisterInstance<IOperationBinder>(binder).SingleInstance();
    }

    private sealed class FixtureBinder(BoundOperation operation) : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto planOperation) => operation;
    }

    private sealed class Caller : ICurrentUser
    {
        public int? Id => UserId;
        public string Name => "secret-inputs-caller";
        public bool IsInternal => false;
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-secret-inputs-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterInstance(Cache).As<ICacheManager>();
        builder.RegisterInstance(new Moq.Mock<IUserTokenService>().Object).As<IUserTokenService>();
    }

    // ── World ───────────────────────────────────────────────────────────────

    private async Task GrantAsync()
    {
        if (await ScalarAsync($"SELECT count(*) FROM team_member WHERE user_id = {UserId}") > 0) return;

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var role = new UserRole { Name = "Secret inputs: everything but system administration", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var team = new Team { Name = "secret-inputs-team", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = UserId });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = 1 });
        });
    }

    private Task<long> ScalarAsync(string sql, string p = null) => Run<SquidDbContext, long>(async context =>
    {
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        if (p != null) command.Parameters.AddWithValue("p", p);

        return Convert.ToInt64(await command.ExecuteScalarAsync());
    });
}
