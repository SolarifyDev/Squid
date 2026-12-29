using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

/// <summary>What becomes of the app's steps when a person changed them: they stay, are made again, or it has to be asked first.</summary>
public sealed partial class PublishService
{
    // A version that has a release deploys the steps it was made with, so nothing is decided about the ones there are now.
    private async Task DecideAboutStepsAsync(bool isPreview, CancellationToken ct)
    {
        if (_ctx.Project == null || DeploysItsRelease) return;

        _ctx.OwnSteps = await ownSteps.ReviewAsync(_ctx.Project, _ctx.FeedId, _ctx.TargetRoles, ct).ConfigureAwait(false);
        _ctx.StepsDecision = await ownSteps.DecideAsync(_ctx.OwnSteps, new OwnStepsAnswer(_ctx.Project.Id, _ctx.Recipe.Kind, _ctx.Command.Steps, _ctx.Command.StepsSha256, isPreview), ct).ConfigureAwait(false);

        if (_ctx.StepsDecision.Keeps) await EnsureKeptStepsPublishItAsync(ct).ConfigureAwait(false);
    }

    private bool KeepsSteps => _ctx.StepsDecision?.Keeps == true;

    // Squid does not write these steps any more, so it cannot put into them what this publish asks for. Rather than leaving it out without a word, it says so.
    private async Task EnsureKeptStepsPublishItAsync(CancellationToken ct)
    {
        var needsPackage = _ctx.Plan.Steps.SelectMany(s => s.Actions).Any(a => a.Package != null);

        if (_ctx.OwnSteps.Steps.Count == 0 || needsPackage && !_ctx.OwnSteps.DeployThePackage)
            throw new StepsChangedByHandException(await ownSteps.DescribeAsync(_ctx.OwnSteps, _ctx.Project.Id, StepsQuestion.NoPackage, ct).ConfigureAwait(false));

        if (!PartsOfApp.AreSame(_ctx.PartsBefore, _ctx.Parts))
            throw AppPartRules.Refused("the app's steps were changed by hand, so Squid cannot change the parts in them. Leave the parts out to publish it with the ones it has, or let Squid make the steps again");

        if (_ctx.Variables.PrefixesInEnvironment.Any(prefix => !_ctx.OwnSteps.Mention(prefix)))
            throw new RecipeInputInvalidException(AppVariableService.Field, $"the app's steps were changed by hand and do not give the app all of its variables. {AddItToTheSteps}");

        if (_ctx.KeepsFolderHere && !_ctx.OwnSteps.Mention(KeptFilesOfRelease.Variable))
            throw new RecipeInputInvalidException(PlanInputNames.KeepFolder, $"the app's steps were changed by hand and do not take along the files in '{_ctx.Inputs[PlanInputNames.KeepFolder].Trim()}', so the app would start without them. Let Squid make the steps again, or give an empty value to stop keeping the folder");

        if (_ctx.HasDatabaseHere && !_ctx.OwnSteps.Mention(KeptFilesOfRelease.DatabaseVariable))
            throw new RecipeInputInvalidException(PlanInputNames.Database, "the app's steps were changed by hand and do not start its database, so the app would not reach it. Let Squid make the steps again, or give an empty value to go on without the database");

        // Which variable the address is in is no matter of the steps.
        foreach (var (name, value) in _ctx.InputValues.Where(i => i.Key != PlanInputNames.DatabaseVariable))
            if (await IsNewAsync(name, value, ct).ConfigureAwait(false) && !_ctx.OwnSteps.Mention(PlanInputVariables.Name(name)))
                throw new RecipeInputInvalidException(name, $"the app's steps were changed by hand and do not use this value. {AddItToTheSteps}");
    }

    private const string AddItToTheSteps = "Add it to them in Deploy, or let Squid make the steps again";

    // What the environment has already is sent along with every version, and was said when it was new.
    private async Task<bool> IsNewAsync(string input, string value, CancellationToken ct)
    {
        if (value.Length == 0 || value == PlanInputs.AutomaticPort) return false;

        return await publishedProjects.FindEnvironmentVariableValueAsync(_ctx.Project.VariableSetId, PlanInputVariables.Name(input), _ctx.Command.EnvironmentId, ct).ConfigureAwait(false) != value;
    }
}
