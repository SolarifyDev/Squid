using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Plans.Previewers.Publishing;

/// <summary>
/// The Dockerfile an app was given, for whoever approves the publish: every command in it runs on the server, so all of it is read, whatever its length. Each line of it is a line of its own, and a long one goes on in the next
/// rather than being cut (<see cref="PersonText.Detail"/>).
/// </summary>
internal static class DockerfileLines
{
    private const int RoomForNumber = 60;

    public static IEnumerable<string> Of(PublishPreviewDto publish)
    {
        if (publish.TakesDockerfileAway) yield return "Take away the Dockerfile the app was given";
        if (publish.LeavesDockerfileUnused) yield return "The Dockerfile the app was given is kept and not used: this version is published with another recipe";

        if (publish.Build is not { Kind: BuildDescriptionKinds.Dockerfile } build) yield break;

        yield return build.UsesOwnDockerfile ? $"Build the project's own Dockerfile. The one the app was given is kept and not used (SHA-256 {build.DockerfileSha256}):" : $"The project has no Dockerfile, so build the one the app was given (SHA-256 {build.DockerfileSha256}):";

        foreach (var line in LinesOf(build.Dockerfile)) yield return line;

        if (build.StartsAsItsImageDoes) yield return "This Dockerfile does not say how the app starts, so the image it starts from decides that";
    }

    private static IEnumerable<string> LinesOf(string text)
    {
        var lines = text.Split('\n');
        var last = text.EndsWith('\n') ? lines.Length - 1 : lines.Length;

        for (var i = 0; i < last; i++)
        {
            var isMore = false;

            foreach (var piece in PiecesOf(lines[i]))
            {
                yield return $"Dockerfile line {i + 1}{(isMore ? ", which goes on" : string.Empty)}: {piece}";

                isMore = true;
            }
        }
    }

    // By what is shown: a character that cannot be seen is written as six.
    private static IEnumerable<string> PiecesOf(string line)
    {
        const int room = PersonText.MaxDetailLength - RoomForNumber;
        int start = 0, shown = 0;

        for (var i = 0; i < line.Length; i++)
        {
            var length = PersonText.HasHiddenCharacters(line[i].ToString()) ? 6 : 1;

            if (shown + length > room && !char.IsLowSurrogate(line[i]))
            {
                yield return line[start..i];
                (start, shown) = (i, 0);
            }

            shown += length;
        }

        yield return line[start..];
    }
}
