using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Constants;

namespace Squid.Core.Services.DeploymentExecution.Pipeline.Phases;

/// <summary>
/// Tells the step that makes an app's database which volume has to be on that server, or which other server has it, and writes down beforehand that one may be made there: whatever happens to the run, Squid
/// knows where to look for the data.
/// </summary>
public sealed class TellDatabasePhase(IServerVolumeStore volumes, IPublishedProjectDataProvider publishedProjects) : IDeploymentPipelinePhase
{
    public int Order => 411;

    public async Task ExecuteAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        if (ctx.AllTargetsContext.Count == 0 || PublishedProjectMarker.TryParse(ctx.Project?.Json) is not { } marker || !HasDatabaseStep(ctx)) return;
        if (!await IsForThisEnvironmentAsync(ctx, ct).ConfigureAwait(false)) return;

        var known = (await volumes.FindDatabasesAsync(ctx.Project.Id, ct).ConfigureAwait(false)).Where(v => v.EnvironmentId == ctx.ExecutionEnvironmentId).ToList();
        var elsewhere = known.Find(v => v.IsMade);

        foreach (var target in ctx.AllTargetsContext)
        {
            var here = known.Find(v => v.MachineId == target.Machine.Id);

            if (here is { IsMade: true }) Tell(target, AppDatabase.KnownVariable, here.Volume);
            else if (elsewhere != null) Tell(target, AppDatabase.ElsewhereVariable, OneLine(elsewhere.MachineName));

            if (here == null && elsewhere == null) await volumes.ExpectDatabaseAsync(Row(ctx, marker, target.Machine), ct).ConfigureAwait(false);
        }
    }

    private static bool HasDatabaseStep(DeploymentTaskContext ctx) => ctx.Steps?.SelectMany(s => s.Actions ?? []).SelectMany(a => a.Properties ?? []).Any(p => p.PropertyName == SpecialVariables.Action.ScriptVariablesFilePrefix && p.PropertyValue == AppDatabase.PasswordPrefix) == true;

    // The step is there for every environment as soon as one has a database. Which ones have is in the release, and that can be older than the database here.
    private async Task<bool> IsForThisEnvironmentAsync(DeploymentTaskContext ctx, CancellationToken ct)
    {
        var name = KeptFilesOfRelease.DatabaseVariable;
        var scope = new VariableScopeContext { EnvironmentId = ctx.ExecutionEnvironmentId };

        if (ctx.Variables?.Any(v => v.Name == name && !string.IsNullOrEmpty(v.Value) && VariableScopeEvaluator.IsApplicable(v, scope)) == true) return true;

        var now = await publishedProjects.FindEnvironmentVariableValueAsync(ctx.Project.VariableSetId, name, ctx.ExecutionEnvironmentId, ct).ConfigureAwait(false);

        return string.IsNullOrEmpty(now) ? false : throw new DeploymentValidationException(KeptFilesOfRelease.DescribeDatabase(ctx.Release?.Version));
    }

    private static void Tell(DeploymentTargetContext target, string variable, string value) => target.EndpointVariables.Add(EndpointVariableFactory.Make(variable, value));

    private static ServerVolume Row(DeploymentTaskContext ctx, PublishedProjectMarker marker, Machine machine) => new()
    {
        SpaceId = ctx.Project.SpaceId,
        MachineId = machine.Id,
        MachineName = machine.Name,
        Volume = AppDatabase.VolumeOf(marker.PackageId, ctx.Project.Id, ctx.ExecutionEnvironmentId),
        Kind = ServerVolumeKinds.Database,
        ProjectId = ctx.Project.Id,
        EnvironmentId = ctx.ExecutionEnvironmentId,
        AppName = ctx.Project.Name,
        EnvironmentName = ctx.Environment?.Name ?? string.Empty,
        IsMade = false,
        CreatedDate = DateTimeOffset.UtcNow
    };

    private static string OneLine(string name) => string.Join(' ', (name ?? string.Empty).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries));
}
