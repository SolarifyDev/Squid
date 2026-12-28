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

        if (_ctx.Parts != null && !_ctx.Recipe.Declaration.RunsParts) throw AppPartRules.Refused(WhyNoParts());
    }

    private static List<string> PartNames(IReadOnlyList<AppPart> parts) => (parts ?? []).Select(p => p.Name).ToList();

    private string WhyNoParts()
    {
        var able = registry.Select(_ctx.Facts).Candidates.Select(c => c.Kind).Where(k => registry.Find(k).Declaration.RunsParts).ToList();
        var ways = new List<string>();

        if (able.Count > 0) ways.Add($"choose the recipe {string.Join(" or ", able)}");
        if (_ctx.PartsBefore == null) ways.Add("leave the parts out to publish it as one program");
        if (ways.Count == 0) ways.Add($"add to the project what the recipe '{PublishedProjectMarker.TryParse(_ctx.Project.Json).Recipe}' needs, which it was published with before");

        return $"the recipe '{_ctx.Recipe.Kind}' cannot run an app with several parts. To go on, {string.Join(", or ", ways)}";
    }
}
