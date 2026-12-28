using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Parts;

/// <summary>The parts a release starts, read from the steps it was made with.</summary>
internal static class PartsOfRelease
{
    /// <summary>Null: its steps know of no parts, so they start one program and leave any others alone. A list nobody could publish counts as none.</summary>
    public static List<AppPart> Of(DeploymentProcessSnapshotDataDto process)
    {
        var written = process.StepSnapshots.Where(s => !s.IsDisabled).SelectMany(s => s.ActionSnapshots).Where(a => !a.IsDisabled).Select(a => a.Properties.GetValueOrDefault(PartsJson.Property)).FirstOrDefault(p => p != null);

        if (PartsJson.TryRead(written) is not { } parts) return null;

        try
        {
            return parts.Count == 0 ? parts : AppPartRules.Checked(parts);
        }
        catch (RecipeInputInvalidException)
        {
            return null;
        }
    }
}
