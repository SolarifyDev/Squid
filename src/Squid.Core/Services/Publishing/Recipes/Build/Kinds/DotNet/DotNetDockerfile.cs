using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Squid.Core.Services.Publishing.Inspectors.DotNet;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.DotNet;

/// <summary>
/// The Dockerfile of a .NET project. Everything in it is a fixed text chosen by <see cref="DotNetBuildChoices"/>: the project's file and the program's name are found inside the container.
/// </summary>
public static class DotNetDockerfile
{
    // When memory runs out the system ends the build and not an app that is online, as for Node.
    private const string EndMeFirst = "{ echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null\n";

    // The same number as the user of Node's images, so files kept for an app belong to the same one. Some of these images have a user with it already.
    private const string AddUser = "{ getent passwd 1000 > /dev/null || useradd --create-home --uid 1000 --shell /bin/bash web; }";

    private const string ProgramFile = ".squid-program";

    // What a project says about how it is published for somebody's own computer does not fit this image: another system, one file, no runtime.
    private const string ForThisImage = "-p:RuntimeIdentifier= -p:SelfContained=false -p:PublishSingleFile=false -p:PublishTrimmed=false -p:PublishAot=false -p:PublishReadyToRun=false -p:UseAppHost=false";

    // Started outside the project, because its global.json often asks for one exact version of the tools that is not in this image.
    private const string Publish = """
        web=()
        while IFS= read -r -d '' file; do
          if grep -Eq '{WebProject}' "$file" && ! grep -Eq '{TestProject}' "$file"; then web+=("$file"); fi
        done < <(find /src \( -name node_modules -o -name vendor -o -name .git \) -prune -o -type f -iname '*.csproj' -print0)
        if [ "${#web[@]}" != 1 ]; then echo "The project has ${#web[@]} web projects, and Squid builds exactly one. Upload one of them, or add a Dockerfile." >&2; exit 1; fi
        cd /
        dotnet publish "${web[0]}" -c Release -f {Target} -o /app {ForThisImage} || exit 1
        dotnet msbuild "${web[0]}" -p:TargetFramework={Target} -getProperty:AssemblyName > /app/{ProgramFile}
        """;

    private const string Start = """
        program="$(cat {ProgramFile})"
        [ -f "$program.dll" ] || { echo "The program of the project was not found among the files it was built into." >&2; exit 1; }
        export ASPNETCORE_HTTP_PORTS="${ASPNETCORE_HTTP_PORTS:-$PORT}"
        exec dotnet "$program.dll"
        """;

    private static readonly Dictionary<DotNetRelease, (string Sdk, string Runtime)> Images = new()
    {
        [DotNetRelease.DotNet8] = ("8.0.428", "8.0.34"),
        [DotNetRelease.DotNet9] = ("9.0.321", "9.0.23"),
        [DotNetRelease.DotNet10] = ("10.0.405", "10.0.16"),
        [DotNetRelease.DotNet11] = ("11.0.101", "11.0.1")
    };

    public static string[] ImagesOf(DotNetBuildChoices choices) => [$"mcr.microsoft.com/dotnet/sdk:{Images[choices.Sdk].Sdk}", $"mcr.microsoft.com/dotnet/aspnet:{Images[choices.Target].Runtime}"];

    public static string Write(DotNetBuildChoices choices)
    {
        var (sdk, runtime) = (ImagesOf(choices)[0], ImagesOf(choices)[1]);
        var text = new StringBuilder();

        Line(text, $"FROM {sdk} AS build");
        Line(text, "ARG SQUID_APP");
        Line(text, "LABEL squid.app=$SQUID_APP");
        Line(text, $"RUN {AddUser} && mkdir /src /app && chown 1000 /src /app");
        Line(text, "USER 1000");
        Line(text, "ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 DOTNET_CLI_UI_LANGUAGE=en");
        Line(text, "COPY --chown=1000 . /src");
        Line(text, $"RUN {InBash(EndMeFirst + Filled(Publish, choices))}");
        Line(text, "");
        Line(text, $"FROM {runtime}");
        Line(text, $"RUN {AddUser}");
        Line(text, "WORKDIR /app");

        // The image names a port of its own, which would win over the one the app is told.
        Line(text, $"ENV PORT={BuildPlan.Port} ASPNETCORE_HTTP_PORTS=");
        Line(text, "COPY --from=build --chown=1000 /app ./");
        Line(text, "USER 1000");
        Line(text, $"EXPOSE {BuildPlan.Port}");
        Line(text, $"CMD {InBash(Filled(Start, choices))}");

        return text.ToString();
    }

    private static string Filled(string script, DotNetBuildChoices choices) => script.ReplaceLineEndings("\n").Replace("{Target}", $"net{(int)choices.Target}.0").Replace("{ForThisImage}", ForThisImage).Replace("{ProgramFile}", ProgramFile).Replace("{WebProject}", DotNetFiles.WebProject).Replace("{TestProject}", DotNetFiles.TestProject);

    private static string InBash(string script) => JsonSerializer.Serialize(new[] { "/bin/bash", "-c", script }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    private static void Line(StringBuilder text, string line) => text.Append(line).Append('\n');
}
