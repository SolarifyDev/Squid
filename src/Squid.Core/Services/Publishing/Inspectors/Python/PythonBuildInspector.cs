using System.Text.RegularExpressions;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Python;

/// <summary>
/// What building a Python project without a Dockerfile has to know beforehand: what installs its packages and from where, and how it starts. As with <see cref="NodeBuildInspector"/>, every
/// fact is one of a fixed list, so that nothing the project's author wrote can become part of a build file.
/// </summary>
public sealed class PythonBuildInspector : IPackageInspector
{
    /// <summary>The value of <see cref="PackageFactKeys.PythonInstaller"/> of a project that names its packages nowhere.</summary>
    public const string NoInstaller = "none";

    private const string UvLock = "uv.lock";
    private const string UvSettings = "uv.toml";
    private const string PoetryLock = "poetry.lock";
    private const string PdmLock = "pdm.lock";
    private const string Pipfile = "Pipfile";
    private const string Manage = "manage.py";
    private const string StreamlitsOwn = "streamlit_app.py";
    private const string Language = "python";

    private static readonly Regex App = StackRules.Pattern(@"^(?<name>app|application|api|server)\s*(?::\s*[A-Za-z_.]+\s*)?=\s*(?:[A-Za-z_]+\.)?(?<class>FastAPI|Flask)\(");
    private static readonly Regex UsesStreamlit = StackRules.Pattern(@"^\s*(?:import|from)\s+streamlit\b");
    private static readonly Regex HasUvicorn = StackRules.Pattern(@"\bfastapi\[[^\]]*(?:standard|all)");
    private static readonly Regex DjangoModule = StackRules.Pattern(@"^[A-Za-z_][A-Za-z0-9_]*/wsgi\.py\z");
    private static readonly Regex PoetryTable = StackRules.Pattern(@"^\s*\[tool\.poetry[\].]");
    private static readonly Regex ProjectTable = StackRules.Pattern(@"^\s*\[project\]");

    public IReadOnlyCollection<string> FilesToProbe { get; } = [UvLock, PoetryLock, PdmLock, Manage];

    public IReadOnlyCollection<string> FilesToRead { get; } = [PythonFiles.Requirements, PythonFiles.Project, Pipfile, UvSettings, ProcfileInspector.FileName, .. PythonFiles.Apps.Keys];

    public Task InspectAsync(PackageInspectionContext context, CancellationToken ct)
    {
        if (!context.HasFile(PythonFiles.Requirements) && !context.HasFile(PythonFiles.Project) && !context.HasFile(Pipfile)) return Task.CompletedTask;

        // First, so that a file this cannot read leaves a project that is not built, and never one whose indexes nobody looked at.
        RecordIndexes(context);
        RecordInstaller(context);
        RecordStart(context);

        return Task.CompletedTask;
    }

    private static void RecordInstaller(PackageInspectionContext context)
    {
        var (installer, file) = InstallerOf(context);

        context.Set(PackageFactKeys.PythonInstaller, installer);

        if (file != null) context.Set(PackageFactKeys.PythonInstallerFile, file);
        if (file == PythonFiles.Project && !context.HasFile("package.json")) context.AddFinding(Finding(PackageFindingKeys.NoLockFile, Language, file));
    }

    // A lock file comes first, then the list of packages. pyproject.toml often holds only the settings of other tools.
    private static (string Installer, string File) InstallerOf(PackageInspectionContext context)
    {
        var project = TextOf(context, PythonFiles.Project);

        if (project != null && context.HasFile(UvLock)) return ("uv", UvLock);
        if (project != null && context.HasFile(PoetryLock)) return ("poetry", PoetryLock);
        if (context.HasFile(PythonFiles.Requirements)) return ("pip", PythonFiles.Requirements);
        if (context.HasFile(PdmLock)) return ("pdm", PdmLock);
        if (context.HasFile(Pipfile)) return ("pipenv", Pipfile);
        if (project != null && ManifestReader.Matches(PoetryTable, project).Any()) return ("poetry", PythonFiles.Project);

        return project != null && ManifestReader.Matches(ProjectTable, project).Any() ? ("uv", PythonFiles.Project) : (NoInstaller, null);
    }

    private static void RecordStart(PackageInspectionContext context)
    {
        var packages = PackagesOf(context);

        if (ProcfileInspector.ProcessesOf(context).Any(p => p.Name == "web")) context.Set(PackageFactKeys.PythonStart, "procfile");
        else if (packages.Contains("django") && context.HasFile(Manage)) RecordDjango(context, packages);
        else if (AppsIn(context) is { Count: > 0 } apps) RecordApp(context, apps, packages);
        else if (StreamlitFileOf(context) is { } file) Record(context, "streamlit", file, null);
    }

    // Which of them it is, the container finds out by itself: a folder's name is a text of the project.
    private static void RecordDjango(PackageInspectionContext context, HashSet<string> packages)
    {
        var modules = context.RelativeFiles().Count(f => DjangoModule.IsMatch(f));

        if (modules > 1 || (modules == 0 && !context.Facts.Is(PackageFactKeys.FilesTruncated))) return;

        context.Set(PackageFactKeys.PythonStart, "django");

        if (packages.Contains("gunicorn")) context.SetTrue(PackageFactKeys.PythonServerListed);
    }

    private static List<(string File, string Name, bool IsFastApi)> AppsIn(PackageInspectionContext context)
    {
        return PythonFiles.Apps.Keys.SelectMany(file => context.TextsOf(file)).SelectMany(f => ManifestReader.Matches(App, f.Text).Select(m => (f.Path, m.Match.Groups["name"].Value, m.Match.Groups["class"].Value == "FastAPI"))).ToList();
    }

    // Of several nobody can tell which one is meant.
    private static void RecordApp(PackageInspectionContext context, List<(string File, string Name, bool IsFastApi)> apps, HashSet<string> packages)
    {
        if (apps.Count > 1) return;

        var (file, name, isFastApi) = apps[0];

        Record(context, isFastApi ? "fastapi" : "flask", file, name);

        if (packages.Contains(isFastApi ? "uvicorn" : "gunicorn")) context.SetTrue(PackageFactKeys.PythonServerListed);
    }

    private static string StreamlitFileOf(PackageInspectionContext context)
    {
        var files = PythonFiles.Apps.Keys.SelectMany(file => context.TextsOf(file)).Where(f => ManifestReader.Matches(UsesStreamlit, f.Text).Any()).Select(f => f.Path).ToList();

        return files.Contains(StreamlitsOwn) ? StreamlitsOwn : files.Count == 1 ? files[0] : null;
    }

    private static void Record(PackageInspectionContext context, string start, string file, string name)
    {
        context.Set(PackageFactKeys.PythonStart, start);
        context.Set(PackageFactKeys.PythonStartFile, file);

        if (name != null) context.Set(PackageFactKeys.PythonStartName, name);
    }

    private static HashSet<string> PackagesOf(PackageInspectionContext context)
    {
        var files = StackRules.Manifests.Where(r => r.Language == Language).SelectMany(rule => context.TextsOf(rule.File).Select(f => (rule, f.Text))).ToList();
        var names = files.SelectMany(f => f.rule.Read(f.Text)).Select(d => d.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (files.Exists(f => ManifestReader.Matches(HasUvicorn, f.Text).Any())) names.Add("uvicorn");

        return names;
    }

    private static void RecordIndexes(PackageInspectionContext context)
    {
        if (TextOf(context, PythonFiles.Requirements) is { } requirements) RecordIndexes(context, PythonFiles.Requirements, PythonIndexes.OfRequirements(requirements));

        foreach (var file in new[] { PythonFiles.Project, UvSettings })
            if (TextOf(context, file) is { } text) RecordIndexes(context, file, PythonIndexes.OfToml(text));
    }

    private static void RecordIndexes(PackageInspectionContext context, string file, IEnumerable<(string Host, int Line)> hosts)
    {
        foreach (var (host, line) in hosts.DistinctBy(h => h.Host).Take(NodeBuildInspector.MaxRegistries))
        {
            var finding = Finding(PackageFindingKeys.PrivateRegistry, PackageInspectionContext.Cap(host), file);

            (finding.Source.Line, finding.NeedsPerson) = (line, true);
            context.AddFinding(finding);
        }
    }

    private static string TextOf(PackageInspectionContext context, string file) => context.TextsOf(file).FirstOrDefault()?.Text;

    private static PackageFinding Finding(string key, string value, string file) => new() { Key = key, Value = value, Source = new PackageFindingSource { File = file }, Confidence = FindingConfidence.High };
}
