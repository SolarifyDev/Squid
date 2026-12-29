using Squid.Core.Services.Publishing.Inspectors;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;

/// <summary>How Squid would build a project: what goes into the Dockerfile, and the same for a person to read. With a <c>Problem</c> it cannot, and the rest is null.</summary>
public sealed record RecognisedBuild(BuildChoices Choices, IReadOnlyList<BuildChoice> Shown, string Problem);

/// <summary>Decides from a package's facts how a Node project without a Dockerfile is built, or says in one sentence why Squid cannot. It reads nothing but the facts.</summary>
public static class BuildRecognition
{
    private const string Node = "node";
    private const string Manifest = "package.json";

    /// <summary>Frameworks whose build leaves files to be served. Whatever their start script runs is for development, so it is not looked at.</summary>
    private static readonly string[] BuildSites = ["vite", "create-react-app", "angular", "docusaurus", "gatsby", "astro"];

    private static readonly Dictionary<string, AppStart> Starts = new(StringComparer.Ordinal) { ["start"] = AppStart.StartScript, ["start:prod"] = AppStart.StartProdScript, ["server.js"] = AppStart.ServerJs, ["index.js"] = AppStart.IndexJs, ["app.js"] = AppStart.AppJs };

    private static readonly Dictionary<string, BuildPackageManager> Managers = new(StringComparer.Ordinal) { ["npm"] = BuildPackageManager.Npm, ["pnpm"] = BuildPackageManager.Pnpm, ["bun"] = BuildPackageManager.Bun, ["yarn"] = BuildPackageManager.Yarn };

    public static RecognisedBuild Read(PackageFacts facts, string runtimeBefore = null)
    {
        var start = Find(facts, PackageFindingKeys.NodeStart);
        var isSite = IsSite(facts, start);

        if (ProblemOf(facts, start, isSite) is { } problem) return new RecognisedBuild(null, null, problem);

        var version = AskedNode(facts);
        var (release, fits) = NodeVersionChoice.For(version.Text, BuildRuntime.VersionOf(runtimeBefore, BuildChoiceNames.Node));
        var manager = facts.Get(PackageFactKeys.NodePackageManager);
        var lockFile = LockFileOf(facts);

        var choices = new BuildChoices
        {
            Kind = isSite ? BuildKind.Site : BuildKind.App,
            Node = release,
            NodeIsNotTheOneAsked = !fits,
            PackageManager = ManagerOf(facts),
            HasLockFile = lockFile != null,
            HasBuildScript = facts.Is(PackageFactKeys.NodeBuildScript),
            Start = isSite ? default : Starts[start.Value],
            StartNeedsDevelopmentPackages = !isSite && facts.Is(PackageFactKeys.NodeStartNeedsDevelopmentPackages)
        };

        List<BuildChoice> shown = [new() { Name = BuildChoiceNames.Node, Value = ((int)release).ToString(), Asked = fits ? null : version.Text, Source = version.Source }, new() { Name = BuildChoiceNames.PackageManager, Value = manager, Source = lockFile == null ? null : new PackageFindingSource { File = lockFile } }];

        if (!isSite) shown.Add(new BuildChoice { Name = BuildChoiceNames.Start, Value = start.Value, Source = start.Source });

        return new RecognisedBuild(choices, shown, null);
    }

    // The framework comes first: "start" of a site is its development server. Without a framework that is known, a project that builds a page and starts nothing is a site.
    private static bool IsSite(PackageFacts facts, PackageFinding start)
    {
        var framework = Find(facts, PackageFindingKeys.Framework)?.Value;

        if (framework != null) return BuildSites.Contains(framework);

        return start == null && facts.Is(PackageFactKeys.NodeBuildScript) && facts.Is(PackageFactKeys.MarkerIndexHtml);
    }

    private static string ProblemOf(PackageFacts facts, PackageFinding start, bool isSite)
    {
        if (facts.Get(PackageFactKeys.NodeError) != null) return "package.json is not valid JSON";

        if (facts.Get(PackageFactKeys.NodeLockFile) == null) return "this version was uploaded before Squid could build projects. Upload it again";

        if (Find(facts, PackageFindingKeys.SubmoduleMissing, f => f.Confidence == FindingConfidence.High) is { } submodule) return $"'{submodule.Value}' is a git submodule and its files are missing: a zip from a Git host never holds them. Upload the project with that folder filled";

        if (AppsToChooseFrom(facts) is { } apps) return $"the project has several apps: {apps}. Upload one of them, or add a Dockerfile";

        // The first framework decides how the whole project runs. With one of another language, building only the Node part would publish a page without its server.
        if (Find(facts, PackageFindingKeys.Framework) is { } framework && framework.Source?.File != Manifest) return $"the project runs with {framework.Value} ({framework.Source?.File}), which Squid cannot build yet. Add a Dockerfile to the project, then it works";

        if (!Managers.ContainsKey(facts.Get(PackageFactKeys.NodePackageManager) ?? "")) return $"Squid cannot build with {facts.Get(PackageFactKeys.NodePackageManager)} yet. Add a Dockerfile to the project, then it works";

        if (ProblemOfLockFile(facts) is { } unread) return unread;

        if (Find(facts, PackageFindingKeys.PrivateRegistry, f => f.NeedsPerson && NodeBuildInspector.FilesWithRegistries.Contains(f.Source.File)) is { } registry) return $"{registry.Source.File} names the private registry '{registry.Value}', and Squid cannot give the build a password yet. Add a Dockerfile to the project, or build it before you upload it";

        if (isSite) return facts.Is(PackageFactKeys.NodeBuildScript) ? null : "package.json has no 'build' script, so Squid does not know how the site is made";

        if (facts.Is(PackageFactKeys.NodeStartRunsBun)) return "the start script runs bun. Squid installs and builds with bun, but runs the app with Node. Let the script start the app with node, or add a Dockerfile to the project";

        return start == null ? "package.json has no 'start' script, and none of server.js, index.js and app.js is there, so Squid does not know how the app starts" : null;
    }

    // Everything is another one for yarn 1. A project that names its version and has no lock file is built the way both understand.
    private static BuildPackageManager ManagerOf(PackageFacts facts) => Managers[facts.Get(PackageFactKeys.NodePackageManager)] is var manager && manager == BuildPackageManager.Yarn && facts.Get(PackageFactKeys.NodeLockFileVersion) == "1" ? BuildPackageManager.YarnClassic : manager;

    private static string ProblemOfLockFile(PackageFacts facts)
    {
        var file = facts.Get(PackageFactKeys.NodeLockFile);

        if (file == "yarn.lock" && facts.Get(PackageFactKeys.NodeLockFileVersion) == null) return "Squid does not know which yarn made yarn.lock. Run 'yarn install' in the project, then upload it again";

        return VersionToName(facts) is { } version ? $"{file} was made by a {version.Split('@')[0]} that Squid does not take by itself. Name yours in package.json, such as \"packageManager\": \"{version}\", and upload the project again" : null;
    }

    // A version that reads the lock file, when the one Squid installs does not. A project that names a version gets that one, whatever its lock file is.
    private static string VersionToName(PackageFacts facts)
    {
        if (facts.Is(PackageFactKeys.NodePackageManagerNamed) || !int.TryParse(facts.Get(PackageFactKeys.NodeLockFileVersion), out var version)) return null;

        return facts.Get(PackageFactKeys.NodePackageManager) switch
        {
            "pnpm" => version switch { < 6 => "pnpm@7.33.7", < 9 => "pnpm@8.15.9", _ => null },
            "yarn" => version switch { 1 or 8 => null, < 6 => "yarn@2.4.3", < 8 => "yarn@3.8.7", _ => "yarn@4.19.0" },
            _ => null
        };
    }

    private static string AppsToChooseFrom(PackageFacts facts)
    {
        var folders = facts.Findings.Where(f => f.Key == PackageFindingKeys.App && f.NeedsPerson).Select(f => $"'{f.Value}'").ToList();

        return folders.Count == 0 ? null : string.Join(", ", folders.Count == 1 ? ["the one at the top", .. folders] : folders);
    }

    // A file made to pin the version comes before the range in package.json.
    private static (string Text, PackageFindingSource Source) AskedNode(PackageFacts facts)
    {
        if (Find(facts, PackageFindingKeys.LanguageVersion(Node)) is { } pinned) return (pinned.Value, pinned.Source);

        return facts.Get(PackageFactKeys.NodeEngines) is { } engines ? (engines, new PackageFindingSource { File = Manifest }) : (null, null);
    }

    private static string LockFileOf(PackageFacts facts) => facts.Get(PackageFactKeys.NodeLockFile) is { } file && file != NodeBuildInspector.NoLockFile ? file : null;

    private static PackageFinding Find(PackageFacts facts, string key, Func<PackageFinding, bool> also = null) => facts.Findings?.Find(f => f.Key == key && (also == null || also(f)));
}
