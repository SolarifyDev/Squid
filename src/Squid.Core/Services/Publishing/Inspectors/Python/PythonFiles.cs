using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Python;

/// <summary>The files Squid looks for a Python app in, by their path from the top of the project. An app anywhere else needs a Procfile that says how it starts.</summary>
public static class PythonFiles
{
    public const string Requirements = "requirements.txt";
    public const string Project = "pyproject.toml";

    public static readonly IReadOnlyDictionary<string, PythonAppFile> Apps = new Dictionary<string, PythonAppFile>(StringComparer.Ordinal)
    {
        ["main.py"] = PythonAppFile.Main, ["app.py"] = PythonAppFile.App, ["application.py"] = PythonAppFile.Application, ["server.py"] = PythonAppFile.Server,
        ["wsgi.py"] = PythonAppFile.Wsgi, ["asgi.py"] = PythonAppFile.Asgi, ["run.py"] = PythonAppFile.Run, ["api.py"] = PythonAppFile.Api,
        ["app/main.py"] = PythonAppFile.AppMain, ["app/app.py"] = PythonAppFile.AppApp, ["app/__init__.py"] = PythonAppFile.AppInit, ["api/main.py"] = PythonAppFile.ApiMain,
        ["src/main.py"] = PythonAppFile.SrcMain, ["src/app.py"] = PythonAppFile.SrcApp, ["streamlit_app.py"] = PythonAppFile.StreamlitApp, ["Home.py"] = PythonAppFile.Home
    };

    public static readonly IReadOnlyDictionary<string, PythonAppName> Names = new Dictionary<string, PythonAppName>(StringComparer.Ordinal) { ["app"] = PythonAppName.App, ["application"] = PythonAppName.Application, ["api"] = PythonAppName.Api, ["server"] = PythonAppName.Server };
}
