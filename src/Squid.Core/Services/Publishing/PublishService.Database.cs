using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

/// <summary>The database Squid makes for an app. It is remembered like the kept folder: only an empty value stops giving it to the app, and its data stays where it is.</summary>
public sealed partial class PublishService
{
    private async Task ChooseDatabaseAsync(bool isPreview, CancellationToken ct)
    {
        var stored = _ctx.Project == null ? null : await publishedProjects.FindEnvironmentVariableValuesAsync(_ctx.Project.VariableSetId, KeptFilesOfRelease.DatabaseVariable, ct).ConfigureAwait(false);
        var here = stored?.GetValueOrDefault(_ctx.Command.EnvironmentId);
        var isAsked = _ctx.Inputs.TryGetValue(PlanInputNames.Database, out var kind);

        if (!isPreview && isAsked) databases.Guard.EnsureMayChange(here, kind ?? string.Empty);
        if (!isAsked && !string.IsNullOrEmpty(here)) _ctx.Inputs[PlanInputNames.Database] = kind = here;

        _ctx.DatabaseBefore = here;
        _ctx.HasDatabaseHere = !string.IsNullOrWhiteSpace(kind);
        _ctx.HasDatabase = _ctx.HasDatabaseHere || stored?.Any(v => v.Key != _ctx.Command.EnvironmentId && !string.IsNullOrEmpty(v.Value)) == true;

        await ChooseDatabaseVariableAsync(ct).ConfigureAwait(false);
    }

    // Kept once it was found: a later version that names another one would otherwise be given another one without a word.
    private async Task ChooseDatabaseVariableAsync(CancellationToken ct)
    {
        var before = string.IsNullOrEmpty(_ctx.DatabaseBefore) ? null : await publishedProjects.FindEnvironmentVariableValueAsync(_ctx.Project.VariableSetId, PlanInputVariables.Name(PlanInputNames.DatabaseVariable), _ctx.Command.EnvironmentId, ct).ConfigureAwait(false);
        var asked = _ctx.Inputs.GetValueOrDefault(PlanInputNames.DatabaseVariable)?.Trim();

        _ctx.ConnectionBefore = string.IsNullOrEmpty(before) ? null : before;

        if (!_ctx.HasDatabaseHere)
        {
            _ctx.Inputs.Remove(PlanInputNames.DatabaseVariable);
            return;
        }

        _ctx.Inputs[PlanInputNames.DatabaseVariable] = !string.IsNullOrEmpty(asked) ? asked : _ctx.ConnectionBefore ?? DatabaseConnection.FindVariable(_ctx.Facts) ?? DatabaseConnection.UsualVariable;
    }

    private void EnsureRecipeMakesDatabase()
    {
        if (!_ctx.HasDatabaseHere || _ctx.Recipe.Declaration.Inputs.Any(i => i.Name == PlanInputNames.Database)) return;

        throw new RecipeInputInvalidException(PlanInputNames.Database, $"the recipe '{_ctx.Recipe.Kind}' cannot give the app a database. Choose a recipe that runs it in a container on a Docker host, or give an empty value to go on without one");
    }

    // The network the two share ends at one server.
    private void EnsureDatabaseIsOnOneServer(List<Machine> placed)
    {
        if (!_ctx.HasDatabaseHere || placed.Count < 2) return;

        throw new RecipeInputInvalidException(PlanInputNames.Database, $"the app would run on {placed.Count} servers ({string.Join(", ", placed.Select(m => m.Name).Order(StringComparer.OrdinalIgnoreCase))}), and each would have a database of its own. Publish it to a role only one server has, or use a database of your own that all of them reach");
    }

    // Checked before the plan is there, because the plan depends on which variables the app has.
    private string ConnectionNow() => _ctx.HasDatabaseHere ? PlanInputs.Validate(new DeploymentPlan { Inputs = [.. ContainerAppPlan.DatabaseInputs()] }, _ctx.Inputs)[PlanInputNames.DatabaseVariable] : null;

    private async Task StoreDatabasePasswordAsync(CancellationToken ct)
    {
        if (_ctx.HasDatabaseHere) _ctx.VariablesChanged |= await databases.Password.EnsureAsync(_ctx.Applied.VariableSetId, _ctx.Command.EnvironmentId, ct).ConfigureAwait(false);
    }

    // Its steps would neither start the database nor put the app on the network with it.
    private async Task<bool> LeavesDatabaseOutAsync(ReleaseEntity release, CancellationToken ct) => _ctx.HasDatabaseHere && !OwnStepsReview.Mention(await StepsOfAsync(release, ct).ConfigureAwait(false), KeptFilesOfRelease.DatabaseVariable);

    private PublishPreviewDatabaseDto DescribeDatabase()
    {
        var kind = _ctx.HasDatabaseHere ? _ctx.InputValues.GetValueOrDefault(PlanInputNames.Database) : null;
        var before = string.IsNullOrEmpty(_ctx.DatabaseBefore) ? null : _ctx.DatabaseBefore;
        var needed = DatabaseNobodyDecidedAbout();

        if (kind == null && before == null && needed == null) return null;

        return new PublishPreviewDatabaseDto
        {
            Kind = kind,
            KindBefore = before,
            Variables = kind == null ? null : DatabaseConnection.For(_ctx.InputValues[PlanInputNames.DatabaseVariable]).Select(v => v.Name).ToList(),
            OnlyOnServer = _ctx.DatabaseElsewhere,
            Migrations = kind == null || before == null ? null : _ctx.Facts.Findings?.FirstOrDefault(f => f.Key == PackageFindingKeys.Migrations)?.Value,
            Needed = needed
        };
    }

    // An app that is given an address already has one, whoever runs it.
    private PublishPreviewNeededDatabaseDto DatabaseNobodyDecidedAbout()
    {
        if (_ctx.DatabaseBefore != null || _ctx.Inputs.ContainsKey(PlanInputNames.Database) || _ctx.Recipe.Declaration.Inputs.All(i => i.Name != PlanInputNames.Database)) return null;

        var found = (_ctx.Facts.Findings ?? []).FirstOrDefault(f => f.Key == PackageFindingKeys.Service && f.Value == AppDatabaseKinds.PostgreSql);
        var variable = DatabaseConnection.FindVariable(_ctx.Facts) ?? DatabaseConnection.UsualVariable;

        if (found == null || _ctx.Variables.NamesInEnvironment.Contains(variable)) return null;

        return new PublishPreviewNeededDatabaseDto { Kind = found.Value, File = found.Source?.File, Variable = variable };
    }

    // Only said, as for the kept files: the script on the target decides.
    private async Task FindDatabaseElsewhereAsync(CancellationToken ct)
    {
        if (!_ctx.HasDatabaseHere || _ctx.Previewed.ProjectId is not { } projectId) return;

        var known = (await readers.Volumes.FindDatabasesAsync(projectId, ct).ConfigureAwait(false)).Where(v => v.EnvironmentId == _ctx.Command.EnvironmentId && v.IsMade).ToList();

        if (known.Count > 0 && !known.Any(v => _ctx.Targets.Any(t => t.Id == v.MachineId))) _ctx.DatabaseElsewhere = known[0].MachineName;
    }
}
