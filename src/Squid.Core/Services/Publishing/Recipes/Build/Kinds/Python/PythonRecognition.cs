using Squid.Core.Services.Publishing.Inspectors.Python;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;

/// <summary>Decides from a package's facts how a Python project without a Dockerfile is built, or says in one sentence why Squid cannot. It reads nothing but the facts.</summary>
public static class PythonRecognition
{
    private const string Python = "python";

    private static readonly Dictionary<string, PythonStart> Starts = new(StringComparer.Ordinal) { ["procfile"] = PythonStart.Procfile, ["django"] = PythonStart.Django, ["fastapi"] = PythonStart.FastApi, ["flask"] = PythonStart.Flask, ["streamlit"] = PythonStart.Streamlit };
    private static readonly Dictionary<string, PythonInstaller> Installers = new(StringComparer.Ordinal) { ["pip"] = PythonInstaller.Pip, ["uv"] = PythonInstaller.Uv, ["poetry"] = PythonInstaller.Poetry };

    /// <summary>What a person writes into a Procfile, for the framework that was found.</summary>
    private static readonly Dictionary<string, string> Examples = new(StringComparer.Ordinal)
    {
        ["django"] = "web: gunicorn mysite.wsgi",
        ["fastapi"] = "web: uvicorn main:app --host 0.0.0.0 --port $PORT",
        ["flask"] = "web: gunicorn main:app",
        ["streamlit"] = "web: streamlit run main.py --server.address 0.0.0.0 --server.port $PORT"
    };

    public static (PythonBuildChoices Choices, IReadOnlyList<BuildChoice> Shown, string Problem) Read(PackageFacts facts, string runtimeBefore = null)
    {
        if (ProblemOf(facts) is { } problem) return (null, null, problem);

        var asked = facts.Findings?.Find(f => f.Key == PackageFindingKeys.LanguageVersion(Python));
        var (release, fits) = PythonVersionChoice.For(asked?.Value, BuildRuntime.VersionOf(runtimeBefore, BuildChoiceNames.Python));
        var file = facts.Get(PackageFactKeys.PythonInstallerFile);

        var choices = new PythonBuildChoices
        {
            Python = release,
            Installer = Installers[facts.Get(PackageFactKeys.PythonInstaller)],
            HasLockFile = file != PythonFiles.Project,
            Start = Starts[facts.Get(PackageFactKeys.PythonStart)],
            File = facts.Get(PackageFactKeys.PythonStartFile) is { } app ? PythonFiles.Apps[app] : default,
            Name = facts.Get(PackageFactKeys.PythonStartName) is { } name ? PythonFiles.Names[name] : default
        };

        return (choices, Shown(facts, choices, fits ? null : asked?.Value, asked?.Source), null);
    }

    private static List<BuildChoice> Shown(PackageFacts facts, PythonBuildChoices choices, string asked, PackageFindingSource source)
    {
        var start = StartFileOf(facts, choices.Start);

        List<BuildChoice> shown =
        [
            new() { Name = BuildChoiceNames.Python, Value = PythonVersionChoice.Written(choices.Python), Asked = asked, Source = source },
            new() { Name = BuildChoiceNames.PackageManager, Value = facts.Get(PackageFactKeys.PythonInstaller), Source = new PackageFindingSource { File = facts.Get(PackageFactKeys.PythonInstallerFile) } },
            new() { Name = BuildChoiceNames.Start, Value = start, Source = new PackageFindingSource { File = start } }
        ];

        if (!facts.Is(PackageFactKeys.PythonServerListed) && PythonDockerfile.ServerOf(choices.Start) is { } server) shown.Add(new BuildChoice { Name = BuildChoiceNames.AddedServer, Value = $"{server.Name} {server.Version}" });

        return shown;
    }

    private static string StartFileOf(PackageFacts facts, PythonStart start) => start switch { PythonStart.Procfile => "Procfile", PythonStart.Django => "manage.py", _ => facts.Get(PackageFactKeys.PythonStartFile) };

    private static string ProblemOf(PackageFacts facts)
    {
        var installer = facts.Get(PackageFactKeys.PythonInstaller);

        if (installer == null) return "this version was uploaded before Squid could build Python projects. Upload it again";

        if (Find(facts, PackageFindingKeys.SubmoduleMissing, f => f.Confidence == FindingConfidence.High) is { } submodule) return $"'{submodule.Value}' is a git submodule and its files are missing: a zip from a Git host never holds them. Upload the project with that folder filled";

        if (facts.Is(PackageFactKeys.NodeBuildScript)) return "the project has a part in Python and one in Node with a 'build' script, and Squid builds one language at a time. Add a Dockerfile to the project, then it works";

        if (Find(facts, PackageFindingKeys.Framework) is { } framework && StackRules.LanguageOf(framework) != Python) return $"the project runs with {framework.Value} ({framework.Source?.File}), which Squid cannot build yet. Add a Dockerfile to the project, then it works";

        if (!Installers.ContainsKey(installer)) return ProblemOfInstaller(installer);

        if (Find(facts, PackageFindingKeys.PrivateRegistry, f => f.NeedsPerson) is { } index) return $"{index.Source.File} takes packages from '{index.Value}', which is private or needs a login, and Squid cannot give the build a password yet. Add a Dockerfile to the project";

        return facts.Get(PackageFactKeys.PythonStart) == null ? $"Squid does not know how the app starts. Add a file named Procfile with one line, such as '{ExampleOf(facts)}', and upload the project again. What the line starts has to be among the project's packages" : null;
    }

    private static string ProblemOfInstaller(string installer) => installer switch
    {
        "pdm" => "Squid cannot build with pdm yet. Run 'pdm export -o requirements.txt' in the project, then upload it again",
        "pipenv" => "Squid cannot build with pipenv yet. Run 'pipenv requirements > requirements.txt' in the project, then upload it again",
        _ => "nothing at the top of the project names its packages. Add a requirements.txt with one package on each line, then upload it again"
    };

    private static string ExampleOf(PackageFacts facts) => Examples.GetValueOrDefault(Find(facts, PackageFindingKeys.Framework)?.Value ?? "", "web: python main.py");

    private static PackageFinding Find(PackageFacts facts, string key, Func<PackageFinding, bool> also = null) => facts.Findings?.Find(f => f.Key == key && (also == null || also(f)));
}
