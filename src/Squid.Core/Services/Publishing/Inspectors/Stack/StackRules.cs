using System.Text.RegularExpressions;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Inspectors.Stack;

/// <summary>A file that lists the packages a project uses, and how to read their names. Its presence says which language the project is written in.</summary>
internal sealed record ManifestRule(string File, string Language, Func<string, IEnumerable<ManifestDependency>> Read);

/// <summary>A file whose presence alone says something.</summary>
internal sealed record FileRule(string File, string Key, string Value);

/// <summary>What it says when a project of a language uses a package whose whole name the pattern matches.</summary>
internal sealed record DependencyRule(string Language, Regex Name, string Key, string Value);

/// <summary>Where a file says which version of its language it wants: the pattern's <c>version</c> group, searched line by line.</summary>
internal sealed record VersionRule(string File, string Language, Regex Version);

/// <summary>
/// The knowledge used to recognise a project, as data: support for one more framework, database or package manager is one more line here. In each list the order is the
/// order of preference, so the first framework reported is the one that decides how the app runs (<c>laravel</c> before <c>vite</c>).
/// </summary>
internal static class StackRules
{
    private const string Node = "node";
    private const string Python = "python";
    private const string DotNet = "dotnet";
    private const string Java = "java";
    private const string Go = "go";
    private const string Php = "php";
    private const string Ruby = "ruby";
    private const string Rust = "rust";
    private const string Elixir = "elixir";

    private const string GradleToolchain = @"JavaLanguageVersion\.of\(\s*(?<version>[0-9]+)|^\s*sourceCompatibility\s*=\s*\D{0,24}(?<version>[0-9]+)";

    public const string AnyProjectFile = "*.csproj";

    public static readonly ManifestRule[] Manifests =
    [
        new("package.json", Node, ManifestReader.JsonObjects("dependencies", "devDependencies")),
        new("requirements.txt", Python, ManifestReader.Lines(@"^\s*(?<name>[A-Za-z0-9][A-Za-z0-9._-]*)")),
        new("pyproject.toml", Python, ManifestReader.Lines(@"(?:^|[\[,])\s*(?:[""'](?<name>[A-Za-z0-9][A-Za-z0-9._-]*)|(?<name>[A-Za-z0-9][A-Za-z0-9._-]*)\s*=)")),
        new("Pipfile", Python, ManifestReader.Lines(@"^\s*[""']?(?<name>[A-Za-z0-9][A-Za-z0-9._-]*)[""']?\s*=")),
        new(AnyProjectFile, DotNet, ManifestReader.Lines(@"(?:<PackageReference\s[^>]*Include|<Project\s[^>]*Sdk)\s*=\s*""(?<name>[A-Za-z0-9._-]+)")),
        new("pom.xml", Java, ManifestReader.Lines(@"<artifactId>\s*(?<name>[A-Za-z0-9._-]+)")),
        new("build.gradle", Java, ManifestReader.Lines(@"[""'](?:[A-Za-z0-9._-]+:)?(?<name>[A-Za-z0-9._-]+)[:""']")),
        new("build.gradle.kts", Java, ManifestReader.Lines(@"[""'](?:[A-Za-z0-9._-]+:)?(?<name>[A-Za-z0-9._-]+)[:""']")),
        // "indirect" marks a library of a library, which the project itself may never use.
        new("go.mod", Go, ManifestReader.Lines(@"^\s*(?:require\s+)?(?<name>[a-z0-9.-]+\.[a-z]+/\S+)\s+v", except: @"//\s*indirect\b")),
        new("composer.json", Php, ManifestReader.JsonObjects("require")),
        new("Gemfile", Ruby, ManifestReader.Lines(@"^\s*gem\s+[""'](?<name>[A-Za-z0-9._-]+)")),
        new("Cargo.toml", Rust, ManifestReader.Lines(@"^\s*(?<name>[A-Za-z0-9_-]+)\s*=")),
        new("mix.exs", Elixir, ManifestReader.Lines(@"\{\s*:(?<name>[a-z0-9_]+)\s*,"))
    ];

    public static readonly FileRule[] Files =
    [
        new("pnpm-lock.yaml", PackageFindingKeys.PackageManager, "pnpm"),
        new("yarn.lock", PackageFindingKeys.PackageManager, "yarn"),
        new("bun.lock", PackageFindingKeys.PackageManager, "bun"),
        new("bun.lockb", PackageFindingKeys.PackageManager, "bun"),
        new("package-lock.json", PackageFindingKeys.PackageManager, "npm"),
        new("npm-shrinkwrap.json", PackageFindingKeys.PackageManager, "npm"),
        new("uv.lock", PackageFindingKeys.PackageManager, "uv"),
        new("poetry.lock", PackageFindingKeys.PackageManager, "poetry"),
        new("pdm.lock", PackageFindingKeys.PackageManager, "pdm"),
        new("Pipfile.lock", PackageFindingKeys.PackageManager, "pipenv"),
        new("composer.lock", PackageFindingKeys.PackageManager, "composer"),
        new("Gemfile.lock", PackageFindingKeys.PackageManager, "bundler"),
        new("hugo.toml", PackageFindingKeys.Framework, "hugo"),
        new("hugo.yaml", PackageFindingKeys.Framework, "hugo"),
        new("prisma/schema.prisma", PackageFindingKeys.Migrations, "prisma"),
        new("alembic.ini", PackageFindingKeys.Migrations, "alembic"),
        new("manage.py", PackageFindingKeys.Migrations, "django"),
        new("artisan", PackageFindingKeys.Migrations, "laravel")
    ];

    /// <summary>The frameworks whose index.html in the project is only the source of the page: a browser shows nothing until it is built.</summary>
    public static readonly string[] BuildTheirIndexPage = ["vite", "create-react-app"];

    public static readonly DependencyRule[] Dependencies =
    [
        Framework(Node, "next", "nextjs"),
        Framework(Node, "nuxt", "nuxt"),
        Framework(Node, "@remix-run/(node|serve)|@react-router/(node|serve)", "remix"),
        Framework(Node, "@sveltejs/kit", "sveltekit"),
        Framework(Node, "astro", "astro"),
        Framework(Node, "@nestjs/core", "nestjs"),
        Framework(Node, "express", "express"),
        Framework(Node, "fastify", "fastify"),
        Framework(Node, "koa", "koa"),
        Framework(Node, "hono", "hono"),
        Framework(Python, "django", "django"),
        Framework(Python, "fastapi", "fastapi"),
        Framework(Python, "flask", "flask"),
        Framework(Python, "streamlit", "streamlit"),
        Framework(DotNet, @"Microsoft\.NET\.Sdk\.BlazorWebAssembly", "blazor-wasm"),
        Framework(DotNet, @"Microsoft\.NET\.Sdk\.Web", "aspnetcore"),
        Framework(DotNet, @"Microsoft\.NET\.Sdk\.Worker", "dotnet-worker"),
        Framework(Java, @"spring-boot-starter(-.+)?|org\.springframework\.boot", "spring-boot"),
        Framework(Java, "quarkus-.+", "quarkus"),
        Framework(Go, "github.com/gin-gonic/gin", "gin"),
        Framework(Go, "github.com/labstack/echo(/v\\d+)?", "echo"),
        Framework(Go, "github.com/gofiber/fiber(/v\\d+)?", "fiber"),
        Framework(Php, "laravel/framework", "laravel"),
        Framework(Php, "symfony/framework-bundle", "symfony"),
        Framework(Ruby, "rails", "rails"),
        Framework(Ruby, "sinatra", "sinatra"),
        Framework(Rust, "axum", "axum"),
        Framework(Rust, "actix-web", "actix"),
        Framework(Elixir, "phoenix", "phoenix"),

        // What only builds the pages comes after every server, whichever language that is in.
        Framework(Node, "@docusaurus/core", "docusaurus"),
        Framework(Node, "gatsby", "gatsby"),
        Framework(Node, "@angular/core", "angular"),
        Framework(Node, "react-scripts", "create-react-app"),
        Framework(Node, "vite", "vite"),

        Service(Node, "pg|postgres|@neondatabase/serverless|@vercel/postgres", "postgresql"),
        Service(Node, "mysql|mysql2", "mysql"),
        Service(Node, "mongodb|mongoose", "mongodb"),
        Service(Node, "redis|ioredis|bullmq", "redis"),
        Service(Node, "sqlite3|better-sqlite3|@libsql/client", "sqlite"),
        Service(Node, "@supabase/(supabase-js|ssr)", "supabase"),
        Service(Node, "firebase|firebase-admin", "firebase"),
        Service(Node, "@aws-sdk/client-s3", "s3"),
        Service(Python, "psycopg|psycopg2|psycopg2[-_]binary|asyncpg", "postgresql"),
        Service(Python, "mysqlclient|pymysql|aiomysql", "mysql"),
        Service(Python, "pymongo|motor", "mongodb"),
        Service(Python, "redis|django[-_]redis", "redis"),
        Service(Python, "aiosqlite", "sqlite"),
        Service(Python, "boto3", "s3"),
        Service(DotNet, @"Npgsql(\..+)?", "postgresql"),
        Service(DotNet, @"MySql\.Data|MySqlConnector|Pomelo\.EntityFrameworkCore\.MySql", "mysql"),
        Service(DotNet, @"Microsoft\.Data\.SqlClient|Microsoft\.EntityFrameworkCore\.SqlServer", "sqlserver"),
        Service(DotNet, @"Microsoft\.(Data|EntityFrameworkCore)\.Sqlite", "sqlite"),
        Service(DotNet, @"MongoDB\.Driver", "mongodb"),
        Service(DotNet, @"StackExchange\.Redis", "redis"),
        Service(Java, "postgresql", "postgresql"),
        Service(Java, "mysql-connector-(j|java)", "mysql"),
        Service(Java, "spring-boot-starter-data-mongodb", "mongodb"),
        Service(Java, "spring-boot-starter-data-redis|jedis", "redis"),
        Service(Go, "github.com/(lib/pq|jackc/pgx(/v\\d+)?)|gorm.io/driver/postgres", "postgresql"),
        Service(Go, "github.com/go-sql-driver/mysql|gorm.io/driver/mysql", "mysql"),
        Service(Go, "go.mongodb.org/mongo-driver(/v\\d+)?", "mongodb"),
        Service(Go, "github.com/(redis|go-redis)/(go-)?redis(/v\\d+)?", "redis"),
        Service(Go, "github.com/mattn/go-sqlite3|modernc.org/sqlite", "sqlite"),
        Service(Php, "predis/predis", "redis"),
        Service(Ruby, "pg", "postgresql"),
        Service(Ruby, "mysql2", "mysql"),
        Service(Ruby, "redis", "redis"),
        Service(Ruby, "sqlite3", "sqlite"),
        Service(Elixir, "postgrex", "postgresql"),

        Migrations(Node, "drizzle-kit", "drizzle"),
        Migrations(Node, "knex", "knex"),
        Migrations(DotNet, @"Microsoft\.EntityFrameworkCore\.(Design|Tools)", "entity-framework"),
        Migrations(Java, "flyway-core", "flyway"),
        Migrations(Java, "liquibase-core", "liquibase")
    ];

    // The first file that says it wins: a file made to pin the version comes before a manifest that only sets a range.
    public static readonly VersionRule[] Versions =
    [
        Version(".nvmrc", Node, @"^\s*v?(?<version>[0-9][0-9.]*|lts/[A-Za-z*]+)"),
        Version(".node-version", Node, @"^\s*v?(?<version>[0-9][0-9.]*)"),
        Version(".python-version", Python, @"^\s*(?<version>[0-9][0-9.]*)"),
        Version("runtime.txt", Python, @"^\s*python-(?<version>[0-9][0-9.]*)"),
        Version("pyproject.toml", Python, @"^\s*requires-python\s*=\s*[""'](?<version>[^""']{1,60})[""']"),
        Version("pyproject.toml", Python, @"^\s*python\s*=\s*[""'](?<version>[^""']{1,60})[""']"),
        Version("global.json", DotNet, @"""version""\s*:\s*""(?<version>[0-9][0-9A-Za-z.-]*)"""),
        Version(AnyProjectFile, DotNet, @"<TargetFramework>\s*net(?<version>[0-9]+\.[0-9]+)"),
        Version("pom.xml", Java, @"<(?:java\.version|maven\.compiler\.release)>\s*(?<version>[0-9][0-9.]*)"),
        Version("build.gradle", Java, GradleToolchain),
        Version("build.gradle.kts", Java, GradleToolchain),
        Version("go.mod", Go, @"^\s*go\s+(?<version>[0-9][0-9.]*)"),
        Version(".ruby-version", Ruby, @"^\s*(?:ruby-)?(?<version>[0-9][0-9.]*)")
    ];

    /// <summary>The language of the manifest that says the project uses a framework; null when a file of another kind says it.</summary>
    public static string LanguageOf(PackageFinding framework)
    {
        var file = framework?.Source?.File;

        return file == null ? null : Array.Find(Manifests, m => PackageFilePattern.IsPattern(m.File) ? PackageFilePattern.Matches(m.File, file) : m.File == file)?.Language;
    }

    /// <summary>The text searched comes from a stranger's package, so the patterns are ones that cannot backtrack: the time taken grows with the text and nothing else.</summary>
    public static Regex Pattern(string pattern, RegexOptions options = RegexOptions.None) => new(pattern, options | RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    private static DependencyRule Framework(string language, string names, string value) => new(language, Whole(names), PackageFindingKeys.Framework, value);

    private static DependencyRule Service(string language, string names, string value) => new(language, Whole(names), PackageFindingKeys.Service, value);

    private static DependencyRule Migrations(string language, string names, string value) => new(language, Whole(names), PackageFindingKeys.Migrations, value);

    private static VersionRule Version(string file, string language, string pattern) => new(file, language, Pattern(pattern));

    private static Regex Whole(string names) => Pattern($"^(?:{names})\\z", RegexOptions.IgnoreCase);
}
