namespace Squid.Message.Models.Publishing;

/// <summary>Everything that varies in a Dockerfile Squid writes for a Python project. As with <see cref="BuildChoices"/>, only picks from fixed lists: no text of a project can reach the Dockerfile.</summary>
public sealed record PythonBuildChoices
{
    public PythonRelease Python { get; init; } = PythonRelease.Python312;

    public PythonInstaller Installer { get; init; }

    public bool HasLockFile { get; init; }

    public PythonStart Start { get; init; }

    /// <summary>One of the files Squid looks for an app in. Not used for a Procfile and for Django.</summary>
    public PythonAppFile File { get; init; }

    /// <summary>The name the app has in <see cref="File"/>, for FastAPI and Flask.</summary>
    public PythonAppName Name { get; init; }
}

/// <summary>The number is the minor version.</summary>
public enum PythonRelease
{
    Python311 = 11,
    Python312 = 12,
    Python313 = 13,
    Python314 = 14
}

public enum PythonInstaller
{
    /// <summary>pip, with <c>requirements.txt</c>.</summary>
    Pip = 0,
    Uv = 1,
    Poetry = 2
}

public enum PythonStart
{
    /// <summary>The <c>web</c> line of the project's Procfile, read when the container starts.</summary>
    Procfile = 0,
    Django = 1,
    FastApi = 2,
    Flask = 3,
    Streamlit = 4
}

public enum PythonAppFile
{
    Main = 0,
    App = 1,
    Application = 2,
    Server = 3,
    Wsgi = 4,
    Asgi = 5,
    Run = 6,
    Api = 7,
    AppMain = 8,
    AppApp = 9,
    AppInit = 10,
    ApiMain = 11,
    SrcMain = 12,
    SrcApp = 13,
    StreamlitApp = 14,
    Home = 15
}

public enum PythonAppName
{
    App = 0,
    Application = 1,
    Api = 2,
    Server = 3
}
