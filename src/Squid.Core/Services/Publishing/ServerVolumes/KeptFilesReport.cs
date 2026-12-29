using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;

namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>
/// The line a script reports the volumes with an app's kept files with. As with <see cref="Outcomes.PublishOutcomeMessages"/>, nothing in it is trusted: only a folder that can be kept and only volumes
/// with the name of this very app count, so no line can make Squid look for, or later delete, the volume of another one.
/// </summary>
public sealed record KeptFilesReport(string Folder, IReadOnlyList<string> Volumes)
{
    public const string Verb = "keptFiles";

    // The longest name of a container and a number.
    private const int MaxLength = 120;

    /// <summary>The last one counts, because the script reports after everything the app wrote. Null when there is none, or it is not to be believed. The volume in use is the last one.</summary>
    public static KeptFilesReport Read(IServiceMessageParser parser, IEnumerable<string> logLines, int projectId, int environmentId)
    {
        if (logLines == null) return null;

        var message = parser.ParseMessages(logLines).LastOrDefault(m => m.Verb == Verb);
        var folder = message?.GetAttribute("folder");
        var volumes = new[] { message?.GetAttribute("before"), message?.GetAttribute("volume") }.Where(v => !string.IsNullOrEmpty(v)).ToList();

        if (string.IsNullOrEmpty(message?.GetAttribute("volume")) || KeepFolderRules.ProblemOf(folder) != null || !volumes.All(v => IsOf(v, projectId, environmentId))) return null;

        return new KeptFilesReport(folder, volumes);
    }

    private static bool IsOf(string volume, int projectId, int environmentId) => volume.Length <= MaxLength && Regex.IsMatch(volume, $@"^squid-[a-z0-9-]+-p{projectId}-e{environmentId}-files-[0-9]+\z", RegexOptions.CultureInvariant);
}
