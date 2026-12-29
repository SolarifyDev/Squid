using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;

namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>Remembers which volumes have an app's files on a server, as soon as its script says so (<see cref="KeptFilesReport"/>). In its own scope, like the publish outcome.</summary>
public sealed class KeptFilesRecorder(ILifetimeScope lifetimeScope, IServiceMessageParser parser) : DeploymentLifecycleHandlerBase
{
    protected override async Task OnScriptOutputReceivedAsync(DeploymentEventContext ctx, CancellationToken ct)
    {
        if (Ctx.Project == null || Ctx.Environment == null) return;

        var report = KeptFilesReport.Read(parser, ctx.ScriptResult?.LinesToRead, Ctx.Project.Id, Ctx.Environment.Id);
        var machine = Ctx.AllTargets.FirstOrDefault(m => m.Name == ctx.MachineName);

        if (report == null || machine == null) return;

        await using var scope = lifetimeScope.BeginLifetimeScope();

        await scope.Resolve<IServerVolumeStore>().RecordFilesAsync(report.Volumes.Select(v => Row(v, report.Folder, machine)).ToList(), ct).ConfigureAwait(false);
    }

    private ServerVolume Row(string volume, string folder, Machine machine) => new()
    {
        SpaceId = Ctx.Project.SpaceId,
        MachineId = machine.Id,
        MachineName = machine.Name,
        Volume = volume,
        Kind = ServerVolumeKinds.Files,
        Folder = folder,
        ProjectId = Ctx.Project.Id,
        EnvironmentId = Ctx.Environment.Id,
        AppName = Ctx.Project.Name,
        EnvironmentName = Ctx.Environment.Name,
        CreatedDate = DateTimeOffset.UtcNow
    };
}
