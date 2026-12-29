using System.Text;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build.Kinds.Node;

/// <summary>
/// Writes the Dockerfile for a Node project that has none. The same choices always give the same text. The project is installed and built as an ordinary user in a first image; the
/// second one holds the app, or only the built files and a web server.
/// </summary>
public static class BuildDockerfile
{
    // Exact versions, so a deployment never builds with something this was not tested with. The full Node image also runs the app: the slim one lacks libraries that packages such as Prisma load.
    private const string Node22Image = "node:22.24.0";
    private const string Node24Image = "node:24.24.0";
    private const string BunImage = "oven/bun:1.5.0";

    /// <summary>Installs packages whose own install scripts nobody approved and says so; from 11 on pnpm stops there. A project that names another version in package.json gets it from pnpm itself.</summary>
    public const string PnpmVersion = "10.34.10";

    /// <summary>What yarn a project gets that names none: the last yarn 1, and one that reads the lock files of most of yarn 4.</summary>
    public const string YarnClassicVersion = "1.22.22";
    public const string YarnVersion = "4.12.0";

    // Corepack comes with Node up to 24. It runs the version a project names, or else the one it was given. Plug'n'Play, the other way yarn installs, needs a loader and a folder outside the project.
    private const string CorepackFolder = "/usr/local/share/corepack";
    private const string YarnSettings = $"COREPACK_HOME={CorepackFolder} COREPACK_ENABLE_DOWNLOAD_PROMPT=0 COREPACK_ENABLE_STRICT=0 YARN_NODE_LINKER=node-modules YARN_ENABLE_TELEMETRY=0";

    private const string PnpmFolder = "/usr/local/lib/node_modules/pnpm";

    /// <summary>
    /// When memory runs out, Linux ends the process with the highest score. A build raises its own, so it ends and not an app that is running on the same server. Where that is not
    /// allowed the build goes on without it. Not in a subshell: the score belongs to a process, and what it starts takes it over.
    /// </summary>
    private const string EndMeFirst = "{ echo 1000 > /proc/self/oom_score_adj; } 2>/dev/null; ";

    private const string SiteFolders = "dist build out .output public";
    private const string AnyPage = "-name index.html -not -path '*/node_modules/*'";

    // Which pages are there before the build, each with a time long ago, so that one the build writes again is told from one it leaves alone.
    private const string RememberPages = "find " + SiteFolders + " " + AnyPage + " -exec touch -d @0 {} + -print > /tmp/pages 2>/dev/null; touch -d @0 /tmp/old; ";

    // The folder nearest the top that holds a page the build made is the site, whatever the tool calls it. A page of the project itself, such as the template in public/, is none.
    private const string FindSite = "for d in " + SiteFolders + "; do f=$({ find \"$d\" " + AnyPage + " -newer /tmp/old; find \"$d\" " + AnyPage + " -not -newer /tmp/old | grep -vxFf /tmp/pages; } 2>/dev/null | awk -F/ '{ print NF, $0 }' | sort -n | head -n 1 | cut -d' ' -f2-); " +
        "if [ -n \"$f\" ]; then cp -r \"$(dirname \"$f\")\" /tmp/site; exit 0; fi; done; echo 'The build made no index.html, so there is no site to show.'; exit 1";

    // A site with a 404.html of its own shows that; any other is one page that finds its way by the address, so every address gets it.
    private static readonly string[] Caddyfile =
    [
        "{", " admin off", " auto_https off", " persist_config off", "}",
        $":{BuildPlan.Port} {{", " root * /srv", " encode gzip", " @own404 file /404.html",
        " handle @own404 {", "  try_files {path} {path}/index.html =404", "  file_server", " }",
        " handle {", "  try_files {path} {path}/index.html /index.html", "  file_server", " }",
        " handle_errors 404 {", "  rewrite * /404.html", "  file_server", " }", "}"
    ];

    public static string Write(BuildChoices choices)
    {
        var text = new StringBuilder();

        AppendBuildStage(text, choices);

        if (choices.Kind == BuildKind.Site) AppendSite(text);
        else AppendApp(text, choices);

        return text.ToString();
    }

    /// <summary>The images a build with these choices needs, for the person to know what it leaves on the server.</summary>
    public static IReadOnlyList<string> Images(BuildChoices choices)
    {
        var images = new List<string> { NodeImage(choices.Node) };

        if (choices.PackageManager == BuildPackageManager.Bun) images.Add(BunImage);
        if (choices.Kind == BuildKind.Site) images.Add(StaticSiteRecipe.ServerImage);

        return images;
    }

    private static void AppendBuildStage(StringBuilder text, BuildChoices choices)
    {
        Line(text, $"FROM {NodeImage(choices.Node)} AS build");
        Line(text, "ARG SQUID_APP");
        Line(text, "LABEL squid.app=$SQUID_APP");

        if (choices.PackageManager == BuildPackageManager.Bun) Line(text, $"COPY --from={BunImage} /usr/local/bin/bun /usr/local/bin/bun");

        AppendPackageManager(text, choices.PackageManager);

        Line(text, "RUN mkdir /app && chown node:node /app");
        Line(text, "USER node");
        Line(text, "WORKDIR /app");
        Line(text, "COPY --chown=node:node . .");
        Line(text, $"RUN {EndMeFirst}{Install(choices)}");

        if (!choices.HasBuildScript) return;

        // The version is part of what follows, so Docker builds each one anew, also when no file changed: a build can fetch the content of a site from somewhere else.
        Line(text, "ARG SQUID_VERSION");
        Line(text, $"RUN {EndMeFirst}{(choices.Kind == BuildKind.Site ? RememberPages : "")}{Program(choices.PackageManager)} run build");
    }

    // The project is not there yet, so nothing of it runs with these rights. A project may have the lock file of one package manager and name another.
    private static void AppendPackageManager(StringBuilder text, BuildPackageManager manager)
    {
        if (manager == BuildPackageManager.Pnpm)
        {
            Line(text, $"RUN {EndMeFirst}npm install -g --ignore-scripts --no-audit --no-fund --no-update-notifier pnpm@{PnpmVersion}");
            Line(text, "ENV COREPACK_ENABLE_STRICT=0");
        }

        if (!IsYarn(manager)) return;

        Line(text, $"ENV {YarnSettings}");
        Line(text, $"RUN {EndMeFirst}corepack enable yarn && corepack prepare yarn@{(manager == BuildPackageManager.YarnClassic ? YarnClassicVersion : YarnVersion)} --activate && chown -R node:node {CorepackFolder}");
    }

    // A start script that runs another one may do that with the package manager, which must not fetch the version the project names each time the app starts.
    private static void AppendPackageManagerForTheStart(StringBuilder text, BuildPackageManager manager)
    {
        if (manager == BuildPackageManager.Pnpm)
        {
            Line(text, $"COPY --from=build {PnpmFolder} {PnpmFolder}");
            Line(text, $"RUN ln -s {PnpmFolder}/bin/pnpm.cjs /usr/local/bin/pnpm && mkdir -p /home/node/.config/pnpm && printf '%s\\n' manage-package-manager-versions=false package-manager-strict=false > /home/node/.config/pnpm/rc && chown -R node:node /home/node/.config");
        }

        if (!IsYarn(manager)) return;

        Line(text, $"COPY --from=build --chown=node:node {CorepackFolder} {CorepackFolder}");
        Line(text, "RUN corepack enable yarn");
        Line(text, $"ENV {YarnSettings} COREPACK_ENABLE_NETWORK=0");
    }

    private static bool IsYarn(BuildPackageManager manager) => manager is BuildPackageManager.Yarn or BuildPackageManager.YarnClassic;

    private static void AppendSite(StringBuilder text)
    {
        Line(text, $"RUN {FindSite}");
        Line(text, $"RUN printf '%s\\n' {string.Join(' ', Caddyfile.Select(l => $"'{l}'"))} > /tmp/Caddyfile");
        Line(text, "");
        Line(text, $"FROM {StaticSiteRecipe.ServerImage}");
        Line(text, "COPY --from=build /tmp/Caddyfile /etc/caddy/Caddyfile");
        Line(text, "COPY --from=build /tmp/site /srv");
        Line(text, "USER 1000:1000");
        Line(text, $"EXPOSE {BuildPlan.Port}");
        Line(text, "CMD [\"caddy\",\"run\",\"--config\",\"/etc/caddy/Caddyfile\"]");
    }

    private static void AppendApp(StringBuilder text, BuildChoices choices)
    {
        Line(text, $"RUN {EndMeFirst}{(choices.StartNeedsDevelopmentPackages ? "" : Prune(choices.PackageManager))}rm -f .env .env.local .env.production .env.production.local .npmrc bunfig.toml{(IsYarn(choices.PackageManager) ? " && rm -rf .yarn/cache .yarn/unplugged" : "")}");
        Line(text, "");
        Line(text, $"FROM {NodeImage(choices.Node)}");
        Line(text, "WORKDIR /app");
        Line(text, $"ENV NODE_ENV=production PORT={BuildPlan.Port} HOSTNAME=0.0.0.0 NPM_CONFIG_UPDATE_NOTIFIER=false");
        Line(text, "COPY --from=build --chown=node:node /app ./");

        if (choices.StartNeedsDevelopmentPackages) AppendPackageManagerForTheStart(text, choices.PackageManager);

        Line(text, "USER node");
        Line(text, $"EXPOSE {BuildPlan.Port}");
        Line(text, $"CMD {Command(choices.Start)}");
    }

    private static string Install(BuildChoices choices) => (choices.PackageManager, choices.HasLockFile) switch
    {
        (BuildPackageManager.Npm, true) => "npm ci --no-audit --no-fund",
        (BuildPackageManager.Npm, false) => "npm install --no-audit --no-fund",
        (BuildPackageManager.Bun, true) => "bun install --frozen-lockfile",
        (BuildPackageManager.Bun, false) => "bun install",
        (BuildPackageManager.Pnpm, true) => "pnpm install --frozen-lockfile",
        (BuildPackageManager.Pnpm, false) => "pnpm install",
        (BuildPackageManager.YarnClassic, true) => "yarn install --frozen-lockfile --non-interactive",
        (BuildPackageManager.Yarn, true) => "yarn install --immutable",
        (BuildPackageManager.YarnClassic or BuildPackageManager.Yarn, false) => "yarn install",
        _ => throw new ArgumentOutOfRangeException(nameof(choices), choices.PackageManager, "Squid has no way to install with this package manager")
    };

    private static string Program(BuildPackageManager manager) => manager switch { BuildPackageManager.Bun => "bun", BuildPackageManager.Pnpm => "pnpm", BuildPackageManager.Yarn or BuildPackageManager.YarnClassic => "yarn", _ => "npm" };

    // Packages bun installed are not npm's to remove, and yarn 2 and later have no way that keeps to the lock file. The others would run the project's own install scripts once more, which often need what was just removed. Without a terminal pnpm asks nothing only in CI.
    private static string Prune(BuildPackageManager manager) => manager switch
    {
        BuildPackageManager.Npm => "npm prune --omit=dev && ",
        BuildPackageManager.Pnpm => "CI=true pnpm prune --prod --ignore-scripts && ",
        BuildPackageManager.YarnClassic => "yarn install --production --frozen-lockfile --ignore-scripts --non-interactive && ",
        _ => ""
    };

    private static string Command(AppStart start) => start switch
    {
        AppStart.StartScript => "[\"npm\",\"run\",\"start\"]",
        AppStart.StartProdScript => "[\"npm\",\"run\",\"start:prod\"]",
        AppStart.ServerJs => StartFile("server.js"),
        AppStart.IndexJs => StartFile("index.js"),
        AppStart.AppJs => StartFile("app.js"),
        _ => throw new ArgumentOutOfRangeException(nameof(start), start, "Squid has no command for this way to start")
    };

    // The first program of a container is not ended by a stop signal it does not handle: Docker would wait 10 seconds and kill it, and the app is offline that long whenever a version is replaced.
    // So Node is started by a shell that passes the signal on. An npm script has npm for that.
    private static string StartFile(string file) => $"[\"sh\",\"-c\",\"node {file} & p=$!; trap 'kill $p' TERM INT; wait $p; s=$?; wait $p 2>/dev/null; exit $s\"]";

    private static string NodeImage(NodeRelease node) => node switch
    {
        NodeRelease.Node22 => Node22Image,
        NodeRelease.Node24 => Node24Image,
        _ => throw new ArgumentOutOfRangeException(nameof(node), node, "Squid has no image for this Node version")
    };

    // A line break is the same on every machine that writes the text.
    private static void Line(StringBuilder text, string line) => text.Append(line).Append('\n');
}
