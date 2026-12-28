namespace Squid.Core.Services.Publishing.Advice;

/// <summary>
/// The files of a package that may be sent to a model. The list is ours and fixed: neither the model nor the package can add to it, and a model that asks for another file is told no. They are the files that say how a
/// program is built, started and set up. Files that may hold a secret are not opened even when they are on it (<c>GitSecretFiles.MayHoldSecret</c>).
/// </summary>
internal static class AdviceFiles
{
    /// <summary>The ones sent with the question, the most telling first, since the limits cut off at the end.</summary>
    public static readonly string[] ToStartWith =
    [
        "squid.yaml", "Dockerfile", .. Anywhere("Procfile", "docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml"), "*/Dockerfile", "*Dockerfile", "*/Dockerfile.*",
        .. Anywhere("package.json", ".env.example", ".env.sample", "README.md", "appsettings.json", "Program.cs", "pyproject.toml", "requirements.txt", "go.mod", "composer.json", "Gemfile", "pom.xml", "build.gradle")
    ];

    /// <summary>The ones a model may ask for as well.</summary>
    public static readonly string[] ToAskFor =
    [
        .. Anywhere("server.js", "server.ts", "server.mjs", "index.js", "index.ts", "index.mjs", "app.js", "app.ts", "app.mjs", "main.js", "main.ts", "routes.js", "routes.ts", "health.js", "health.ts"),
        .. Anywhere("next.config.js", "next.config.mjs", "next.config.ts", "nuxt.config.ts", "vite.config.js", "vite.config.ts", "nest-cli.json", "ecosystem.config.js", "turbo.json", "pnpm-workspace.yaml"),
        .. Anywhere("main.py", "app.py", "server.py", "wsgi.py", "asgi.py", "manage.py", "settings.py", "config.py", "urls.py", "routes.py", "gunicorn.conf.py", "Pipfile", "setup.py"),
        .. Anywhere("Startup.cs", "launchSettings.json", "appsettings.Production.json", "global.json"), "*.csproj",
        .. Anywhere("main.go", "server.go", "routes.go", "config.go", "Cargo.toml", "main.rs"),
        .. Anywhere("application.yml", "application.yaml", "application.properties", "build.gradle.kts", "Application.java"),
        .. Anywhere("config.ru", "puma.rb", "routes.rb", "artisan", "web.php", "api.php"),
        .. Anywhere("nginx.conf", "default.conf", "Caddyfile", "entrypoint.sh", "docker-entrypoint.sh", "start.sh", "run.sh", "Makefile", "fly.toml", "render.yaml", "app.json", "vercel.json", "netlify.toml")
    ];

    public static bool MayAskFor(string path) => !PackageFilePattern.IsPattern(path) && ToStartWith.Concat(ToAskFor).Any(wanted => PackageFilePattern.IsPattern(wanted) ? PackageFilePattern.Matches(wanted, path) : wanted == path);

    private static IEnumerable<string> Anywhere(params string[] names) => names.SelectMany(name => new[] { name, $"*/{name}" });
}
