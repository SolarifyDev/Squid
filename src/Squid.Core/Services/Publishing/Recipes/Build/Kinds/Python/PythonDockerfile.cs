using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Squid.Core.Services.Publishing.Inspectors.Python;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Python;

/// <summary>
/// The Dockerfile of a Python project. Everything in it is a fixed text chosen by <see cref="PythonBuildChoices"/>. What a project says about its start, the line of a Procfile and the name of
/// Django's folder, is read inside the container when it starts, so it never passes through a Dockerfile or a shell of the server.
/// </summary>
public static class PythonDockerfile
{
    public const string UvVersion = "0.14.0";
    public const string PoetryVersion = "2.5.4";
    public const string GunicornVersion = "27.0.1";
    public const string UvicornVersion = "0.58.0";

    // When memory runs out the system ends the build and not an app that is online, as for Node.
    private const string EndMeFirst = "{ echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; ";

    // The same number as the user of Node's images, so files kept for an app belong to the same one.
    private const string AddUser = "useradd --create-home --uid 1000 --shell /bin/bash app";
    private const string PipInstall = "pip install --no-cache-dir --disable-pip-version-check --root-user-action=ignore";

    // A browser keeps connections open without asking anything, and one of them would stop an app with a single thread.
    private const string Gunicorn = "exec gunicorn --bind \"0.0.0.0:$PORT\" --threads 8";

    private static readonly Dictionary<PythonRelease, string> Images = new() { [PythonRelease.Python311] = "python:3.11.18", [PythonRelease.Python312] = "python:3.12.16", [PythonRelease.Python313] = "python:3.13.18", [PythonRelease.Python314] = "python:3.14.11" };

    private const string StartProcfile = """
        web="$(tr -d '\r' < Procfile | sed -n 's/^[[:space:]]*web[[:space:]]*:[[:space:]]*//p' | head -n 1)"
        [ -n "$web" ] || { echo "The Procfile has no line 'web: ...', so nothing says how the app starts." >&2; exit 1; }
        exec /bin/bash -c "$web"
        """;

    // The settings can be anywhere in the project. Files are collected at the start because the settings often need a password, which a build never gets.
    private const string StartDjango = """
        set -- */wsgi.py
        [ "$#" = 1 ] && [ -f "$1" ] || { echo "Django's wsgi.py was not found in exactly one folder of the project." >&2; exit 1; }
        if grep -rqsE '^[[:space:]]*STATIC_ROOT[[:space:]]*=' --include='*.py' --exclude-dir=.venv .; then
          python manage.py collectstatic --noinput || { echo "'manage.py collectstatic' failed, so the app was not started. The lines above say why." >&2; exit 1; }
        fi

        """ + Gunicorn + " \"${1%/wsgi.py}.wsgi\"";

    public static string ImageOf(PythonRelease release) => Images[release];

    public static string Write(PythonBuildChoices choices)
    {
        var text = new StringBuilder();

        AppendBuild(text, choices);
        Line(text, "");
        AppendApp(text, choices);

        return text.ToString();
    }

    /// <summary>The web server a framework is started with, and its version; null when the project says itself what starts it.</summary>
    public static (string Name, string Version)? ServerOf(PythonStart start) => start switch
    {
        PythonStart.Django or PythonStart.Flask => ("gunicorn", GunicornVersion),
        PythonStart.FastApi => ("uvicorn", UvicornVersion),
        _ => null
    };

    private static void AppendBuild(StringBuilder text, PythonBuildChoices choices)
    {
        Line(text, $"FROM {ImageOf(choices.Python)} AS build");
        Line(text, "ARG SQUID_APP");
        Line(text, "LABEL squid.app=$SQUID_APP");

        // The project is not there yet, so nothing of it runs with these rights.
        if (InstallerPackage(choices.Installer) is { } installer) Line(text, $"RUN {EndMeFirst}{installer}");

        Line(text, $"RUN {AddUser} && mkdir /app && chown app:app /app");
        Line(text, "USER app");
        Line(text, "WORKDIR /app");
        Line(text, "ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv UV_PYTHON=/usr/local/bin/python UV_PYTHON_DOWNLOADS=never UV_NO_CACHE=1 POETRY_VIRTUALENVS_IN_PROJECT=true POETRY_NO_INTERACTION=1");
        Line(text, "COPY --chown=app:app . .");
        Line(text, $"RUN {EndMeFirst}/usr/local/bin/python -m venv .venv && {Install(choices)}");

        // Another package may have brought it along, in the version it needs.
        if (ServerOf(choices.Start) is { } server) Line(text, $"RUN {EndMeFirst}python -c 'import {server.Name}' 2>/dev/null || .venv/bin/{PipInstall} {server.Name}=={server.Version}");
    }

    private static void AppendApp(StringBuilder text, PythonBuildChoices choices)
    {
        Line(text, $"FROM {ImageOf(choices.Python)}");
        Line(text, $"RUN {AddUser}");
        Line(text, "WORKDIR /app");
        Line(text, $"ENV PATH=/app/.venv/bin:$PATH VIRTUAL_ENV=/app/.venv PYTHONUNBUFFERED=1 PORT={BuildPlan.Port}");
        Line(text, "COPY --from=build --chown=app:app /app ./");
        Line(text, "USER app");
        Line(text, $"EXPOSE {BuildPlan.Port}");
        Line(text, $"CMD {JsonSerializer.Serialize(new[] { "/bin/bash", "-c", StartOf(choices) }, new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping })}");
    }

    private static string InstallerPackage(PythonInstaller installer) => installer switch
    {
        PythonInstaller.Uv => $"{PipInstall} uv=={UvVersion}",
        // In a place of its own: it brings many packages, and the project may need others of the same name.
        PythonInstaller.Poetry => $"python -m venv /opt/poetry && /opt/poetry/bin/{PipInstall} poetry=={PoetryVersion} && ln -s /opt/poetry/bin/poetry /usr/local/bin/poetry",
        _ => null
    };

    private static string Install(PythonBuildChoices choices) => (choices.Installer, choices.HasLockFile) switch
    {
        (PythonInstaller.Pip, _) => $".venv/bin/{PipInstall} -r {PythonFiles.Requirements}",
        (PythonInstaller.Uv, true) => "uv sync --locked --no-dev --inexact",
        (PythonInstaller.Uv, false) => "uv sync --no-dev --inexact",
        (PythonInstaller.Poetry, _) => "poetry install --only main --no-root",
        _ => throw new ArgumentOutOfRangeException(nameof(choices), choices.Installer, "Squid has no way to install with this package manager")
    };

    private static string StartOf(PythonBuildChoices choices) => (choices.Start switch
    {
        PythonStart.Procfile => StartProcfile,
        PythonStart.Django => StartDjango,
        PythonStart.Flask => $"{Gunicorn}{FolderOf(choices.File, " --chdir ")} {ModuleOf(choices.File)}:{NameOf(choices.Name)}",
        PythonStart.FastApi => $"exec uvicorn --host 0.0.0.0 --port \"$PORT\"{FolderOf(choices.File, " --app-dir ")} {ModuleOf(choices.File)}:{NameOf(choices.Name)}",
        PythonStart.Streamlit => $"exec streamlit run {PathOf(choices.File)} --server.address 0.0.0.0 --server.port \"$PORT\" --server.headless true --browser.gatherUsageStats false",
        _ => throw new ArgumentOutOfRangeException(nameof(choices), choices.Start, "Squid does not know how to start this")
    }).ReplaceLineEndings("\n").Trim('\n');

    private static string PathOf(PythonAppFile file) => PythonFiles.Apps.Single(f => f.Value == file).Key;

    private static string NameOf(PythonAppName name) => PythonFiles.Names.Single(n => n.Value == name).Key;

    // What is in "src" is imported without that folder's name; every other folder is a package of the project.
    private static bool IsInSource(PythonAppFile file) => PathOf(file).StartsWith("src/", StringComparison.Ordinal);

    private static string FolderOf(PythonAppFile file, string option) => IsInSource(file) ? option + "src" : "";

    private static string ModuleOf(PythonAppFile file)
    {
        var path = PathOf(file)[..^".py".Length];

        return (IsInSource(file) ? path["src/".Length..] : path).Replace("/__init__", "", StringComparison.Ordinal).Replace('/', '.');
    }

    private static void Line(StringBuilder text, string line) => text.Append(line).Append('\n');
}
