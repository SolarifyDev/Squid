using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;

/// <summary>Projects with a list of Python packages that answer requests: Django, FastAPI, Flask, Streamlit, and whatever a Procfile starts.</summary>
public sealed class PythonBuild : IBuildKind
{
    // Settings with a login, and folders a person's own computer made. pip and Poetry would take a login from the first ones.
    private static readonly string[] NeverBuilt = ["**/.venv", "**/venv", "**/__pycache__", "**/pip.conf", "**/pip.ini", "**/poetry.toml", "**/.netrc", "**/.pypirc"];

    public string Language => "Python";

    // Many a project in another language has a list of Python packages for its tools, so without a framework of Python's another kind goes first.
    public bool Owns(PackageFacts facts) => facts.Findings?.Exists(f => f.Key == PackageFindingKeys.Language && f.Value == "python") == true && (!facts.Is(PackageFactKeys.NodePackageJson) || StackRules.LanguageOf(facts.Findings.Find(f => f.Key == PackageFindingKeys.Framework)) == "python");

    public BuildDraft Read(PackageFacts facts, string runtimeBefore = null)
    {
        var (choices, shown, problem) = PythonRecognition.Read(facts, runtimeBefore);

        return problem != null ? new BuildDraft { Problem = problem } : DraftOf(choices, facts.Get(PackageFactKeys.PythonInstallerFile)) with { Shown = shown };
    }

    public static BuildDraft DraftOf(PythonBuildChoices choices, string projectFile) => new()
    {
        Kind = BuildDescriptionKinds.Python,
        Dockerfile = PythonDockerfile.Write(choices),
        ProjectFile = projectFile,
        LeftOut = NeverBuilt,
        RefusesLoginsOfPackages = true,
        TakesPort = true
    };
}
