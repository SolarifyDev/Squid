using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing;

public sealed partial class PublishService
{
    private void ChooseParts()
    {
        var app = PublishedProjectMarker.TryParse(_ctx.Project?.Json);

        _ctx.PartsBefore = app?.Parts;
        _ctx.Parts = PartsOfApp.Choose(_ctx.Command.Parts, app);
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
