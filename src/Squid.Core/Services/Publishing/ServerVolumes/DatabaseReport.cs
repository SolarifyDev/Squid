using System.Globalization;
using System.Text.RegularExpressions;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;

namespace Squid.Core.Services.Publishing.ServerVolumes;

/// <summary>The line the script reports the volume of an app's database with. As with <see cref="KeptFilesReport"/>, only one with the name of this very app counts.</summary>
public sealed record DatabaseReport(string Volume, int Version)
{
    public const string Verb = "databaseVolume";

    private const int MaxLength = 120;

    public static DatabaseReport Read(IServiceMessageParser parser, IEnumerable<string> logLines, int projectId, int environmentId)
    {
        if (logLines == null) return null;

        var message = parser.ParseMessages(logLines).LastOrDefault(m => m.Verb == Verb);
        var volume = message?.GetAttribute("volume");

        if (volume == null || !IsOf(volume, projectId, environmentId) || !int.TryParse(message.GetAttribute("version"), NumberStyles.None, CultureInfo.InvariantCulture, out var version)) return null;

        return new DatabaseReport(volume, version);
    }

    private static bool IsOf(string volume, int projectId, int environmentId) => volume.Length <= MaxLength && Regex.IsMatch(volume, $@"^squid-[a-z0-9-]+-p{projectId}-e{environmentId}-database-data\z", RegexOptions.CultureInvariant);
}
