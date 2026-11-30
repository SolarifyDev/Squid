using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// Records the text of every query a piece of code sends to Postgres, through an EF command interceptor on the scope's <see cref="SquidDbContext"/>,
/// optionally while a role-scope frame is active (the frame the authorization pipe enters for a message), so a list query's SQL can be pinned
/// with and without role-scope filtering.
/// </summary>
public sealed class SqlCapture : DbCommandInterceptor
{
    private static readonly object FrameOwner = new();

    public List<string> Commands { get; } = [];

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Commands.Add(command.CommandText);

        return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
    }

    public Action<ContainerBuilder> Registration(string connectionString) => builder =>
    {
        var options = new DbContextOptionsBuilder<SquidDbContext>().UseNpgsql(connectionString).UseSnakeCaseNamingConvention().AddInterceptors(this).Options;

        builder.Register(c => new SquidDbContext(options, new InternalUser(), c.Resolve<IAuditDocumentRegistry>())).AsSelf().As<DbContext>().AsImplementedInterfaces().InstancePerLifetimeScope();
    };

    /// <summary>A frame granting <paramref name="permission"/> only within <paramref name="grant"/>, as a scoped role would; null means no frame (an internal caller).</summary>
    public static ResourceScopeFrame Restricted(Permission permission, RoleScopeGrant grant) => new([new PermissionGrants(permission, [grant])]);

    public static async Task<T> InFrameAsync<T>(IResourceScopeContext context, ResourceScopeFrame frame, Func<Task<T>> read)
    {
        if (frame == null) return await read().ConfigureAwait(false);

        context.Enter(FrameOwner, frame);

        try
        {
            return await read().ConfigureAwait(false);
        }
        finally
        {
            context.Exit(FrameOwner);
        }
    }
}
