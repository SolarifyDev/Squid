using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;
using YamlDotNet.Core;

namespace Squid.Core.Services.Publishing.Inspectors;

/// <summary>
/// What building a Node project without a Dockerfile has to know beforehand: its package manager and lock file, how it starts, whether it holds several apps, and whether its packages
/// come from a place that wants a password. Every choice is one of a fixed list, so that nothing the project's author wrote can become part of a build file.
/// </summary>
public sealed class NodeBuildInspector : IPackageInspector
{
    public const int MaxRegistries = 10;

    /// <summary>The value of <see cref="PackageFactKeys.NodeLockFile"/> of a project without one.</summary>
    public const string NoLockFile = "none";

    private const string Manifest = "package.json";
    private const string InAnyFolder = "*/package.json";
    private const string NpmSettings = ".npmrc";
    private const string PnpmLock = "pnpm-lock.yaml";
    private const string PnpmWorkspace = "pnpm-workspace.yaml";
    private const string BuildScript = "build";
    private const string Page = "index.html";
    private const string Dockerfile = "Dockerfile";
    private const string IgnoreFile = ".dockerignore";

    private static readonly string[] Bun = ["bun", "bunx"];

    // In order of preference: a project with a script for production means that one.
    private static readonly string[] StartScripts = ["start:prod", "start"];
    private static readonly string[] StartFiles = ["server.js", "index.js", "app.js"];

    // In order of preference, for a project with several lock files that does not say which one counts.
    private static readonly (string Manager, string File)[] LockFiles = [("npm", "package-lock.json"), ("npm", "npm-shrinkwrap.json"), ("pnpm", PnpmLock), ("yarn", "yarn.lock"), ("bun", "bun.lock"), ("bun", "bun.lockb")];
    private static readonly string[] Managers = LockFiles.Select(l => l.Manager).Distinct().ToArray();

    // Their packages are there to show or test the project.
    private static readonly string[] SideFolders = ["example", "examples", "test", "tests", "__tests__", "fixtures", "e2e"];

    // Anybody can install from these: npm's own and its public mirrors.
    private static readonly string[] PublicRegistries = ["registry.npmjs.org", "registry.yarnpkg.com", "registry.npmmirror.com", "npm.jsr.io"];

    // Where pnpm-workspace.yaml names them.
    private static readonly string[] RegistrySettings = ["registry", "registries", "namedRegistries"];

    // They start other scripts and packages, not all of which can be told from the text ("run-s start:*").
    private static readonly string[] RunOthers = ["npm", "npx", "bun", "bunx", "pnpm", "yarn", "run-s", "run-p", "npm-run-all"];

    private static readonly Regex PnpmLockVersion = StackRules.Pattern(@"^lockfileVersion:\s*['""]?(?<version>[0-9]{1,3})(?:\.[0-9]{1,3})?['""]?\s*$");
    private static readonly Regex Registry = StackRules.Pattern(@"^\s*(?:@[^:=\s]+:)?registry\s*=\s*(?<address>\S+)");
    private static readonly Regex Credential = StackRules.Pattern(@"^\s*//(?<host>[A-Za-z0-9.-]+)[^=\s]*:(?:_authToken|_auth|_password)\s*=");

    public IReadOnlyCollection<string> FilesToProbe { get; } = [.. LockFiles.Select(l => l.File), .. StartFiles, Page, Dockerfile, IgnoreFile];

    public IReadOnlyCollection<string> FilesToRead => [Manifest, InAnyFolder, NpmSettings, PnpmWorkspace];

    public IReadOnlyCollection<string> FilesToReadTheStartOf => [PnpmLock];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        var root = context.TextsOf(Manifest).Select(f => Read(f.Text)).FirstOrDefault();

        if (root != null) RecordRoot(context, root);

        RecordApps(context, root != null && (IsApp(context, root) || StartFileOf(context) != null));

        return Task.CompletedTask;
    }

    private static PackageJson Read(string text) => PackageJson.Read(text, Managers);

    private static void RecordRoot(PackageInspectionContext context, PackageJson root)
    {
        RecordPackageManager(context, root);
        RecordStart(context, root);
        RecordRegistries(context);

        // With a Dockerfile of its own the project is built with that, and then Docker does use the file.
        if (context.HasFile(IgnoreFile) && !context.HasFile(Dockerfile)) context.AddFinding(Finding(PackageFindingKeys.IgnoreFileNotUsed, IgnoreFile, IgnoreFile));
    }

    private static void RecordPackageManager(PackageInspectionContext context, PackageJson root)
    {
        var found = LockFiles.Where(l => context.HasFile(l.File)).ToList();
        var chosen = found.Where(l => l.Manager == root.DeclaredManager).Concat(found).FirstOrDefault();

        context.Set(PackageFactKeys.NodePackageManager, chosen.Manager ?? root.DeclaredManager ?? Managers[0]);
        context.Set(PackageFactKeys.NodeLockFile, chosen.File ?? NoLockFile);

        if (root.DeclaredManager != null && (chosen.Manager ?? root.DeclaredManager) == root.DeclaredManager) context.SetTrue(PackageFactKeys.NodePackageManagerNamed);
        if (chosen.File == PnpmLock && VersionOf(context.StartOf(PnpmLock)) is { } version) context.Set(PackageFactKeys.NodeLockFileVersion, version);

        if (chosen.File == null && root.HasDependencies) context.AddFinding(Finding(PackageFindingKeys.NoLockFile, "node", Manifest));
    }

    private static string VersionOf(string start) => start == null ? null : ManifestReader.Matches(PnpmLockVersion, start).Select(m => m.Match.Groups["version"].Value).FirstOrDefault();

    private static void RecordStart(PackageInspectionContext context, PackageJson root)
    {
        if (StartOf(root) is { } script) RecordStartScript(context, root, script);
        else if (StartFileOf(context) is { } file) context.AddFinding(Finding(PackageFindingKeys.NodeStart, file, file));
    }

    private static void RecordStartScript(PackageInspectionContext context, PackageJson root, string script)
    {
        context.AddFinding(Finding(PackageFindingKeys.NodeStart, script, Manifest));

        var words = root.WordsOf(script);

        if (NeedsDevelopmentPackages(root, words)) context.SetTrue(PackageFactKeys.NodeStartNeedsDevelopmentPackages);
        if (Bun.Any(words.Contains)) context.SetTrue(PackageFactKeys.NodeStartRunsBun);
    }

    // A program of a package usually has the package's name (tsx, nodemon, vite); TypeScript's does not. Too often yes only makes an image larger, wrongly no breaks the app.
    private static bool NeedsDevelopmentPackages(PackageJson root, IReadOnlySet<string> words)
    {
        return words.Any(w => root.DevelopmentPackages.Contains(w) || RunOthers.Contains(w) || (w == "tsc" && root.DevelopmentPackages.Contains("typescript")));
    }

    private static string StartOf(PackageJson package) => StartScripts.FirstOrDefault(package.Scripts.ContainsKey);

    private static string StartFileOf(PackageInspectionContext context, string folder = "") => StartFiles.FirstOrDefault(file => context.HasFile(folder + file));

    private static void RecordApps(PackageInspectionContext context, bool rootIsApp)
    {
        var folders = context.TextsOf(InAnyFolder).Where(f => f.Path.Contains('/')).Select(f => (Folder: f.Path[..f.Path.LastIndexOf('/')], f.Text)).Where(f => !IsSideFolder(f.Folder)).Select(f => (f.Folder, Package: Read(f.Text))).ToList();
        var apps = folders.Where(f => IsApp(context, f.Package, f.Folder + "/")).ToList();

        foreach (var (folder, _) in apps) context.AddFinding(Finding(PackageFindingKeys.App, PackageInspectionContext.Cap(folder), $"{folder}/{Manifest}", needsPerson: rootIsApp || apps.Count > 1));

        foreach (var (folder, _) in folders.Except(apps)) if (StartFileOf(context, folder + "/") is { } file) context.AddFinding(PerhapsAnApp(folder, file));
    }

    private static PackageFinding PerhapsAnApp(string folder, string file)
    {
        var finding = Finding(PackageFindingKeys.App, PackageInspectionContext.Cap(folder), $"{folder}/{file}");

        finding.Confidence = FindingConfidence.Medium;

        return finding;
    }

    private static bool IsSideFolder(string folder) => folder.Split('/').Any(SideFolders.Contains);

    // A folder starts, or it builds a page of its own. One with only a file such as index.js is more often a library, so it is reported as less sure and nobody has to choose because of it.
    // The files of a folder are found only among the names that are kept of a package (PackageArchiveScanner.MaxRetainedNames); those of the root always.
    private static bool IsApp(PackageInspectionContext context, PackageJson package, string folder = "") => StartOf(package) != null || (package.Scripts.ContainsKey(BuildScript) && context.HasFile(folder + Page));

    // Only the host: the rest of the address, and the lines about it, may hold a password.
    private static void RecordRegistries(PackageInspectionContext context)
    {
        foreach (var file in context.TextsOf(NpmSettings)) RecordRegistries(context, NpmSettings, PrivateHosts(file.Text));

        // Only pnpm reads this file.
        if (context.Facts.Get(PackageFactKeys.NodePackageManager) != "pnpm") return;

        foreach (var file in context.TextsOf(PnpmWorkspace)) RecordRegistries(context, PnpmWorkspace, HostsOfWorkspace(file.Text));
    }

    private static void RecordRegistries(PackageInspectionContext context, string file, IEnumerable<(string Host, int Line)> hosts)
    {
        foreach (var (host, line) in hosts.DistinctBy(h => h.Host).Take(MaxRegistries))
            context.AddFinding(Finding(PackageFindingKeys.PrivateRegistry, PackageInspectionContext.Cap(host), file, line, needsPerson: !PublicRegistries.Contains(host)));
    }

    // A file that is not valid says what could be read before the mistake; pnpm refuses it in its own words.
    private static List<(string Host, int Line)> HostsOfWorkspace(string text)
    {
        var hosts = new List<(string, int)>();

        try
        {
            foreach (var value in YamlScalars.Walk(text, PnpmWorkspace).Where(v => !v.IsAlias && RegistrySettings.Contains(v.Path[0])))
                if (HostOf(value.Value) is { } host && !PublicRegistries.Contains(host)) hosts.Add((host, value.Line));
        }
        catch (Exception ex) when (ex is YamlException or YamlLimitException)
        {
            return hosts;
        }

        return hosts;
    }

    private static IEnumerable<(string Host, int Line)> PrivateHosts(string text)
    {
        var named = ManifestReader.Matches(Registry, text).Select(m => (Host: HostOf(m.Match.Groups["address"].Value), m.Line)).Where(h => h.Host != null && !PublicRegistries.Contains(h.Host));
        var withCredential = ManifestReader.Matches(Credential, text).Select(m => (Host: m.Match.Groups["host"].Value.ToLowerInvariant(), m.Line));

        return named.Concat(withCredential);
    }

    // Quotes are allowed around the address. They are taken off its ends only: cut at one inside a password, the rest would name the user as the host.
    private static string HostOf(string address) => Uri.TryCreate(address.Trim('"', '\''), UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host : null;

    private static PackageFinding Finding(string key, string value, string file, int? line = null, bool needsPerson = false)
    {
        return new PackageFinding { Key = key, Value = value, Source = new PackageFindingSource { File = PackageInspectionContext.Cap(file), Line = line }, Confidence = FindingConfidence.High, NeedsPerson = needsPerson };
    }
}
