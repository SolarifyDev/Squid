using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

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
    private const string BuildScript = "build";

    // In order of preference: a project with a script for production means that one.
    private static readonly string[] StartScripts = ["start:prod", "start"];
    private static readonly string[] StartFiles = ["server.js", "index.js", "app.js"];
    private static readonly string[] Scripts = [.. StartScripts, BuildScript];

    // In order of preference, for a project with several lock files that does not say which one counts.
    private static readonly (string Manager, string File)[] LockFiles = [("npm", "package-lock.json"), ("npm", "npm-shrinkwrap.json"), ("pnpm", "pnpm-lock.yaml"), ("yarn", "yarn.lock"), ("bun", "bun.lock"), ("bun", "bun.lockb")];
    private static readonly string[] Managers = LockFiles.Select(l => l.Manager).Distinct().ToArray();

    // Their packages are there to show or test the project.
    private static readonly string[] SideFolders = ["example", "examples", "test", "tests", "__tests__", "fixtures", "e2e"];

    // Anybody can install from these: npm's own and its public mirrors.
    private static readonly string[] PublicRegistries = ["registry.npmjs.org", "registry.yarnpkg.com", "registry.npmmirror.com", "npm.jsr.io"];

    private static readonly Regex Registry = StackRules.Pattern(@"^\s*(?:@[^:=\s]+:)?registry\s*=\s*(?<address>\S+)");
    private static readonly Regex Credential = StackRules.Pattern(@"^\s*//(?<host>[A-Za-z0-9.-]+)[^=\s]*:(?:_authToken|_auth|_password)\s*=");

    public IReadOnlyCollection<string> FilesToProbe { get; } = [.. LockFiles.Select(l => l.File), .. StartFiles];

    public IReadOnlyCollection<string> FilesToRead => [Manifest, InAnyFolder, NpmSettings];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        var root = context.TextsOf(Manifest).Select(f => Read(f.Text)).FirstOrDefault();

        if (root != null) RecordRoot(context, root);

        RecordApps(context, root != null && StartOf(root) != null);

        return Task.CompletedTask;
    }

    private static PackageJson Read(string text) => PackageJson.Read(text, Scripts, Managers);

    private static void RecordRoot(PackageInspectionContext context, PackageJson root)
    {
        RecordPackageManager(context, root);
        RecordStart(context, root);
        RecordRegistries(context);
    }

    private static void RecordPackageManager(PackageInspectionContext context, PackageJson root)
    {
        var found = LockFiles.Where(l => context.HasFile(l.File)).ToList();
        var chosen = found.Where(l => l.Manager == root.DeclaredManager).Concat(found).FirstOrDefault();

        context.Set(PackageFactKeys.NodePackageManager, chosen.Manager ?? root.DeclaredManager ?? Managers[0]);
        context.Set(PackageFactKeys.NodeLockFile, chosen.File ?? NoLockFile);

        if (chosen.File == null && root.HasDependencies) context.AddFinding(Finding(PackageFindingKeys.NoLockFile, "node", Manifest));
    }

    private static void RecordStart(PackageInspectionContext context, PackageJson root)
    {
        if (StartOf(root) is { } script) context.AddFinding(Finding(PackageFindingKeys.NodeStart, script, Manifest));
        else if (StartFiles.FirstOrDefault(context.HasFile) is { } file) context.AddFinding(Finding(PackageFindingKeys.NodeStart, file, file));
    }

    private static string StartOf(PackageJson package) => StartScripts.FirstOrDefault(package.Scripts.Contains);

    private static void RecordApps(PackageInspectionContext context, bool rootStarts)
    {
        var folders = context.TextsOf(InAnyFolder).Where(f => f.Path.Contains('/')).Select(f => (Folder: f.Path[..f.Path.LastIndexOf('/')], f.Text)).Where(f => IsApp(context, f.Folder, f.Text)).Select(f => f.Folder).ToList();

        foreach (var folder in folders) context.AddFinding(Finding(PackageFindingKeys.App, PackageInspectionContext.Cap(folder), $"{folder}/{Manifest}", needsPerson: rootStarts || folders.Count > 1));
    }

    // A library has a build too, but no page of its own.
    private static bool IsApp(PackageInspectionContext context, string folder, string text)
    {
        if (folder.Split('/').Any(SideFolders.Contains)) return false;

        var package = Read(text);

        return StartOf(package) != null || (package.Scripts.Contains(BuildScript) && context.HasFile($"{folder}/index.html"));
    }

    // Only the host: the rest of the address, and the lines about it, may hold a password.
    private static void RecordRegistries(PackageInspectionContext context)
    {
        foreach (var file in context.TextsOf(NpmSettings))
            foreach (var (host, line) in PrivateHosts(file.Text).DistinctBy(h => h.Host).Take(MaxRegistries))
                context.AddFinding(Finding(PackageFindingKeys.PrivateRegistry, PackageInspectionContext.Cap(host), NpmSettings, line, needsPerson: true));
    }

    private static IEnumerable<(string Host, int Line)> PrivateHosts(string text)
    {
        var named = ManifestReader.Matches(Registry, text).Select(m => (Host: HostOf(m.Match.Groups["address"].Value), m.Line)).Where(h => h.Host != null && !PublicRegistries.Contains(h.Host));
        var withCredential = ManifestReader.Matches(Credential, text).Select(m => (Host: m.Match.Groups["host"].Value.ToLowerInvariant(), m.Line));

        return named.Concat(withCredential);
    }

    private static string HostOf(string address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri.Host : null;

    private static PackageFinding Finding(string key, string value, string file, int? line = null, bool needsPerson = false)
    {
        return new PackageFinding { Key = key, Value = value, Source = new PackageFindingSource { File = PackageInspectionContext.Cap(file), Line = line }, Confidence = FindingConfidence.High, NeedsPerson = needsPerson };
    }
}
