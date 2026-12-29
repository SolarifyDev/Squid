using Shouldly;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Models.Publishing;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>What the tests of apps of several parts share. Part <c>web</c> is public; every part serves a page with its version. See <see cref="PublishRecipeDockerTest"/>.</summary>
public abstract class PublishRecipePartsDockerTest : PublishRecipeDockerTest
{
    protected const string WebDockerfile = $"FROM {BuiltImage}\nCOPY www /www\nCMD [\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]\n";

    /// <summary>A version that never answers.</summary>
    protected const string Broken = $"FROM {BuiltImage}\nCMD [\"sh\",\"-c\",\"exit 3\"]\n";

    protected static PublishedApp NewApp(params string[] parts)
    {
        var app = new PublishedApp { Parts = Parts(parts) };

        // Waiting is what these tests would spend their time on.
        app.Constants["WATCH_SECONDS"] = "2";

        return app;
    }

    protected static List<AppPart> Parts(params string[] names) => names.Select(n => new AppPart { Name = n, Folder = n, Public = n == "web", Port = n == "web" ? 8080 : null }).ToList();

    protected static (string Path, string Content)[] FilesOf(string version, params string[] parts) => [("app/readme.md", "parts"), .. parts.SelectMany(p => new[] { ($"app/{p}/Dockerfile", WebDockerfile), ($"app/{p}/www/index.html", version) })];

    protected static (string Path, string Content)[] FilesOf(PublishedApp app, string version) => FilesOf(version, app.Parts.Select(p => p.Folder ?? p.Name).Where(f => f != "link").Append("worker").Distinct().ToArray());

    private static void SetTimes(PublishedApp app)
    {
        // The constants of the parts are not in the script of an app that never had any.
        foreach (var (name, value) in new[] { ("PARTS_WATCH_SECONDS", "4"), ("PART_STOP_SECONDS", "1") })
            if (app.Parts == null) app.Constants.Remove(name);
            else app.Constants[name] = value;
    }

    protected static async Task<ScriptRun> DeployAsync(PublishedApp app, string version, (string Path, string Content)[] files = null)
    {
        SetTimes(app);

        return await app.DeployAsync(new DockerfileRecipe(), files ?? FilesOf(app, version), version, healthTimeoutSeconds: 20);
    }

    protected static async Task<ScriptRun> DeployedAsync(PublishedApp app, string version, (string Path, string Content)[] files = null)
    {
        var run = await DeployAsync(app, version, files);

        run.ExitCode.ShouldBe(0, run.Describe($"version {version} must come online"));

        return run;
    }

    protected static Task<RunningScript> StartAsync(PublishedApp app, string version, Action<DockerShim> shim, (string Path, string Content)[] files = null)
    {
        SetTimes(app);

        return app.StartAsync(new DockerfileRecipe(), files ?? FilesOf(app, version), app.NewShim(shim), version);
    }

    /// <summary>All of this version and nothing else: every container runs, has its image and is of one deployment.</summary>
    protected static void ShouldBeOnline(PublishedApp app, string version, params string[] internalParts)
    {
        string[] names = [app.ContainerName, .. internalParts.Select(app.PartContainer)];

        app.ContainersOf().ShouldBe(names.Order(StringComparer.Ordinal).ToArray());
        names.Select(n => ImageOf(n).Split(':')[1]).Distinct().ShouldBe([version]);
        names.Where(n => !app.IsRunning(n)).ShouldBeEmpty("every part runs");
        names.Select(n => Docker("inspect", "--format", "{{index .Config.Labels \"squid.deployment\"}}", n).Output.Trim()).Distinct().Count().ShouldBe(1, "all containers are of one deployment");
    }

    protected static string ImageOf(string container) => Docker("inspect", "--format", "{{.Config.Image}}", container).Output.Trim();

    protected static string AddressOf(string container) => Docker("inspect", "--format", "{{range .NetworkSettings.Networks}}{{.IPAddress}}{{end}}", container).Output.Trim();

    protected static string Fetch(string container, string url) => Docker("exec", container, "wget", "-qO-", url).Output.Trim();

    protected static ScriptRun Docker(params string[] arguments) => Run("docker", arguments, null, TimeSpan.FromSeconds(60));
}
