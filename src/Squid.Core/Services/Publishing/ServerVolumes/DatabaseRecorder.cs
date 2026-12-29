using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;

namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>Remembers that an app's database was made on a server, as soon as its script says so (<see cref="DatabaseReport"/>). In its own scope, like <see cref="KeptFilesRecorder"/>.</summary>
public sealed class DatabaseRecorder(ILifetimeScope lifetimeScope, IServiceMessageParser parser) : DeploymentLifecycleHandlerBase
{
    protected override async Task OnScriptOutputReceivedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        if (Ctx.Project == null || Ctx.Environment == null) return;

        var report = DatabaseReport.Read(parser, ctx.ScriptResult?.LinesToRead, Ctx.Project.Id, Ctx.Environment.Id);
        var machine = Ctx.AllTargets.FirstOrDefault(m => m.Name == ctx.MachineName);

        if (report == null || machine == null) return;

        await using var scope = lifetimeScope.BeginLifetimeScope();

        await scope.Resolve<IServerVolumeStore>().RecordDatabaseAsync(machine.Id, report.Volume, report.Version, ct).ConfigureAwait(false);
    }
}
