using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Machines;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>
/// Tells the script of a published app which volumes with its files have to be on that server, and which are on another one. The script decides, because only it knows what the server has and whether the app runs there at all.
/// Asked now and not taken from the release, which can be older than the files.
/// </summary>
public sealed class TellKeptFilesPhase(IServerVolumeStore volumes, IMachineDataProvider machines) : IDeploymentPipelinePhase
{
    public int Order => 410;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (ctx.AllTargetsContext.Count == 0 || PublishedProjectMarker.TryParse(ctx.Project?.Json) == null) return;

        var known = (await volumes.FindFilesAsync(ctx.Project.Id, ct).ConfigureAwait(false)).Where(v => v.EnvironmentId == ctx.Deployment.EnvironmentId).ToList();
        var names = await NamesOfAsync(known, ct).ConfigureAwait(false);

        foreach (var target in ctx.AllTargetsContext)
        {
            var here = known.Where(v => v.MachineId == target.Machine.Id).ToList();
            var elsewhere = known.Where(v => here.All(h => h.Folder != v.Folder)).Select(v => $"{v.Folder} {names[v.MachineId]}").Distinct().ToList();

            Tell(target, KeptFiles.KnownVariable, here.Select(v => $"{v.Folder} {v.Volume}"));
            Tell(target, KeptFiles.ElsewhereVariable, elsewhere);
            Tell(target, KeptFiles.ServerVariable, [OneLine(target.Machine.Name)]);
        }
    }

    private static void Tell(DeploymentTargetContext target, string variable, IEnumerable<string> lines)
    {
        var text = string.Join('\n', lines);

        if (text.Length > 0) target.EndpointVariables.Add(EndpointVariableFactory.Make(variable, text));
    }

    private async Task<Dictionary<int, string>> NamesOfAsync(List<ServerVolume> known, CancellationToken ct)
    {
        var ids = known.Select(v => v.MachineId).Distinct().ToList();
        var found = ids.Count == 0 ? [] : await machines.GetMachinesByIdsAsync(ids, ct).ConfigureAwait(false);

        return ids.ToDictionary(id => id, id => OneLine(found.FirstOrDefault(m => m.Id == id)?.Name ?? $"{known.First(v => v.MachineId == id).MachineName}, which was deleted in Squid"));
    }

    // Each is one line for the script.
    private static string OneLine(string name) => string.Join(' ', (name ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
}
