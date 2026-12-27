using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Identity;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Project;

namespace Squid.IntegrationTests.Services.Authorization.Frozen;

/// <summary><see cref="FrozenWorld"/> in a real Postgres, and the real authorization step deciding what a caller of it may send.</summary>
public abstract class FrozenWorldTestBase<TClass> : IntegrationTestBase<TClass>
{
    protected const int Workers = 6;

    protected FrozenWorldTestBase(string topic, string databaseName) : base(topic, databaseName, AccountServiceFakes.Register)
    {
    }

    protected virtual Task PutWorldIntoDatabaseAsync() => RunSqlAsync(FrozenWorld.Sql() + FrozenWorld.SqlSinceTheLastRelease());

    // ── The world ───────────────────────────────────────────────────────────────────────────────

    protected async Task SeedAsync()
    {
        await SeedBuiltInRolesAsync();
        await PutWorldIntoDatabaseAsync();
        await SeedBuiltInRolesAsync();
    }

    // What every start of the server does.
    private Task SeedBuiltInRolesAsync() => Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));

    /// <summary>Deleted the way it is in the product, which leaves everything but the project itself.</summary>
    protected async Task DeleteProjectAsync(int projectId)
    {
        await using var scope = ScopeOf(FrozenCallers.All.Single(caller => caller.IsInternal));

        await scope.Resolve<IMediator>().SendAsync<DeleteProjectsCommand, DeleteProjectsResponse>(new DeleteProjectsCommand { Ids = [projectId] });

        (await Run<SquidDbContext, bool>(db => db.Set<Project>().AnyAsync(p => p.Id == projectId))).ShouldBeFalse();
    }

    protected string ConnectionString => CurrentScope.Resolve<SquidDbContext>().Database.GetConnectionString();

    protected Task RunSqlAsync(string sql) => Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(sql.Replace("{", "{{").Replace("}", "}}")));

    protected ILifetimeScope ScopeOf(FrozenCaller caller) => CurrentScope.BeginLifetimeScope(builder => builder.RegisterInstance(UserOf(caller)).As<ICurrentUser>().SingleInstance());

    // ── Deciding ────────────────────────────────────────────────────────────────────────────────

    protected async Task<string> DecideAllAsync(FrozenCaller caller, List<FrozenMessage> messages, CancellationToken ct)
    {
        await using var scope = ScopeOf(caller);

        var step = new AuthorizationSpecification<IContext<IMessage>>(scope.Resolve<IAuthorizationService>(), scope.Resolve<ICurrentUser>(), scope.Resolve<IMessageScopeTargetResolver>(), scope.Resolve<IResourceScopeContext>());
        var decisions = new char[messages.Count];

        for (var i = 0; i < messages.Count; i++) decisions[i] = await DecideAsync(step, messages[i], ct);

        return new string(decisions);
    }

    private static async Task<char> DecideAsync(AuthorizationSpecification<IContext<IMessage>> step, FrozenMessage message, CancellationToken ct)
    {
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns((IMessage)message.Create());

        try
        {
            await step.BeforeExecute(context.Object, ct);
            await step.AfterExecute(context.Object, ct);

            return 'Y';
        }
        catch (Exception ex)
        {
            return LetterOf(ex, message);
        }
    }

    private static char LetterOf(Exception ex, FrozenMessage message) => ex switch
    {
        SystemResourceChangeDeniedException => 'S',
        PermissionDeniedException => '-',
        ResourcesInSeveralSpacesException => 'm',
        ResourceInUngrantedSpaceException => 'x',
        PrivateProjectException => 'p',
        _ => throw new InvalidOperationException($"{message.Name} failed instead of being allowed or refused", ex)
    };

    private static ICurrentUser UserOf(FrozenCaller caller) => caller.IsInternal ? new InternalUser() : new Caller(caller.IsUnidentified ? null : FrozenWorld.UserIdOf(caller));

    private sealed record Caller(int? Id) : ICurrentUser
    {
        public string Name => $"caller{Id}";
        public bool IsInternal => false;
    }
}
