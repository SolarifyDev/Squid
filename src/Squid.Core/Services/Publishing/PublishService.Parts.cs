using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.Core.Services.Publishing;

public sealed partial class PublishService
{
    // Going back to a version means going back to what it was, so its release says what the parts are when the request does not. A refused one is published as a new version instead, with those the app has.
    private async Task ChoosePartsAsync(CancellationToken ct)
    {
        _ctx.GivenInputs = new Dictionary<string, string>(_ctx.Command.Inputs ?? []);
        PartInputs.AddTo(_ctx.GivenInputs, _ctx.Command.Parts);

        var app = PublishedProjectMarker.TryParse(_ctx.Project?.Json);

        _ctx.PartsBefore = app?.Parts;
        _ctx.Parts = PartsOfApp.Choose(_ctx.Command.Parts, app);

        if (_ctx.ExistingRelease == null) return;

        await LookForPartsOfReleaseAsync(_ctx.ExistingRelease, ct).ConfigureAwait(false);

        if (_ctx.Command.Parts == null && _ctx.PartsLeftAloneOn.Count == 0) _ctx.Parts = _ctx.ReleaseParts ?? (_ctx.PartsBefore == null ? null : []);
    }

    // An app that never had parts has no release with any.
    private async Task LookForPartsOfReleaseAsync(ReleaseEntity release, CancellationToken ct)
    {
        if (_ctx.PartsBefore == null) return;

        var steps = await StepsOfAsync(release, ct).ConfigureAwait(false);
        var machines = new DeploymentTargetFinder.DeploymentMachineSelection { SpecificMachineIds = PlacedMachineIds().ToHashSet() };

        _ctx.ReleaseParts = PartsOfRelease.Of(steps);
        _ctx.PartsLeftAloneOn = await readers.RunningParts.FindLeftAloneAsync(_ctx.Project, steps, new PartsDestination(_ctx.Command.EnvironmentId, machines), ct).ConfigureAwait(false);
    }

    private void EnsureRecipeRunsParts()
    {
        if (_ctx.Parts == null || _ctx.Recipe.Declaration.RunsParts) return;

        var able = registry.Select(_ctx.Facts).ValidKinds.Where(k => registry.Find(k).Declaration.RunsParts);
        var orOne = _ctx.PartsBefore == null ? ", or leave the parts out to publish it as one program" : string.Empty;

        throw AppPartRules.Refused($"the recipe '{_ctx.Recipe.Kind}' cannot run an app with several parts. To go on, choose the recipe {string.Join(" or ", able)}{orOne}");
    }

    private static List<string> PartNames(IReadOnlyList<AppPart> parts) => (parts ?? []).Select(p => p.Name).ToList();
}
