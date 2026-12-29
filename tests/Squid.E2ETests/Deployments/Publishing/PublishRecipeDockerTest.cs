using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Inspectors;
using Squid.Core.Services.Publishing.Inspectors.Compose;
using Squid.Core.Services.Publishing.Inspectors.Stack;
using Squid.Core.Services.Publishing.Inspectors.Variables;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Core.Services.Publishing.Recipes.StaticSite;
using Squid.Core.VariableSubstitution;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: HIGH. The archive is a real zip, inspected by the real inspection service with the real inspectors; the real recipe renders the real embedded
/// bash script; the deployment's own variable substitution fills it in; and that exact script runs under real bash against the real Docker daemon on this machine
/// (the target's side of a deployment). Only the Tentacle hop is left out: the extraction folder the deploy-package step would publish is made by extracting the
/// same zip into a temp folder. The static site's server is the real <c>caddy:2</c> when the machine has it or can pull it; on a machine that can do neither (offline) a
/// stand-in image built from busybox, tagged with a unique name and removed afterwards, answers to the same <c>caddy file-server --root --listen</c> command line, so the
/// script, the mount and the swap are still exercised but caddy itself is not. Every test is skipped (returns) when there is no Docker daemon, no bash, or the OS is Windows.
/// The tests are spread over classes that run side by side, because most of their time is waiting. Every app has a name, a port and a folder of its own.
/// </summary>
public abstract class PublishRecipeDockerTest
{
    protected const string BuiltImage = "busybox";

    protected const string Serve = "httpd -p 8080 -h /www; sleep 2;";

    protected static string Shell(string command) => System.Text.Json.JsonSerializer.Serialize(new[] { "sh", "-c", command });

    // What the server would record for this output, read by its own reader.
    protected static PublishOutcome Outcome(ScriptRun run) => PublishOutcomeMessages.Read(new ServiceMessageParser(), run.Output.Split('\n').Select(l => l.TrimEnd('\r'))) ?? throw new Xunit.Sdk.XunitException(run.Describe("the script reported no outcome"));

    /// <summary>One published app on one free port, with everything it creates on the machine removed afterwards.</summary>
    protected sealed class PublishedApp : IDisposable
    {
        private static readonly HttpClient Http = new();

        private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-e2e-publish-{Guid.NewGuid():N}");
        private int _deployments;

        public PublishedApp()
        {
            Directory.CreateDirectory(_root);

            PackageId = $"e2e-{Guid.NewGuid():N}"[..16];
            HostPort = FreePort();
        }

        public string PackageId { get; private set; }

        public int HostPort { get; set; }

        public bool AutomaticPort { get; set; }

        /// <summary>The port asked for in the container; null for the one its package declares.</summary>
        public int? ContainerPort { get; set; }

        /// <summary>The app's variables, sent by the real script handler; null for an app that has none.</summary>
        public Dictionary<string, string> Variables { get; set; }

        public bool WithoutVariablesFile { get; set; }

        /// <summary>The folder it keeps; null for an app that keeps none, empty for one that keeps none here but does in another environment.</summary>
        public string KeepFolder { get; set; }

        /// <summary>What Squid remembers of its files on this server, "folder volume" on a line; null when it never had any here.</summary>
        public string KnownFiles { get; set; }

        public string FilesElsewhere { get; set; }

        public string ServerName { get; set; }

        /// <summary>The kind of database Squid makes for it; null for an app that has none, empty for one that has none here but does in another environment.</summary>
        public string Database { get; set; }

        public string DatabasePassword { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>The volume Squid remembers on this server.</summary>
        public string KnownDatabase { get; set; }

        public string DatabaseElsewhere { get; set; }

        public string DatabaseContainer => $"{ContainerName}-database";

        /// <summary>The step before the app's, as the plan has it. Another version of PostgreSQL than the plan's is for a machine that has only that one.</summary>
        public async Task<ScriptRun> RunDatabaseStepAsync(int version = AppDatabase.Version) => Run("/bin/bash", [await PrepareDatabaseStepAsync(version)], null, TimeSpan.FromMinutes(5), _root);

        public async Task<RunningScript> StartDatabaseStepAsync(int version, DockerShim shim) => RunningScript.Start(await PrepareDatabaseStepAsync(version), shim, _root);

        private async Task<string> PrepareDatabaseStepAsync(int version)
        {
            var context = new RecipeRenderContext { PackageId = PackageId, Facts = new PackageFacts { Values = { [PackageFactKeys.DockerfileExposePort] = "8080" } }, TargetRoles = ["web"], HasDatabase = true };
            var action = (await new DockerfileRecipe().RenderAsync(context, CancellationToken.None)).Steps.Single(s => s.Name == AppDatabase.StepName).Actions[0];
            var script = action.Properties[Squid.Message.Constants.SpecialVariables.Action.ScriptBody];
            var prefix = action.Properties[Squid.Message.Constants.SpecialVariables.Action.ScriptVariablesFilePrefix];
            var path = Path.Combine(_root, $"database-{++_deployments}.sh");

            script.ShouldBe(AppDatabase.Script(PackageId));

            if (version != AppDatabase.Version) script = AppDatabase.Script(PackageId, version);

            await File.WriteAllTextAsync(path, Substitute(script, "/not-used-by-this-step", "1.0.0", null, false));

            if (!WithoutVariablesFile) File.WriteAllBytes(VariablesFile, ScriptVariablesFile.Build(prefix, [new() { Name = AppDatabase.PasswordVariable, Value = DatabasePassword }]).Content);

            return path;
        }

        /// <summary>The parts it runs as; null for an app that never had any.</summary>
        public List<AppPart> Parts { get; set; }

        /// <summary>The variables of single parts.</summary>
        public Dictionary<(string Part, string Name), string> PartVariables { get; set; }

        public string PartContainer(string part) => $"{ContainerName}.{part}";

        /// <summary>What happens in the extraction folder before the script runs, for things a zip written here cannot hold, such as a link.</summary>
        public Action<string> AfterExtraction { get; set; }

        /// <summary>Constants of the script a test cannot wait for or bring about, by name. The script has to have them.</summary>
        public Dictionary<string, string> Constants { get; } = new();

        public string LastScript { get; private set; }

        public string VariablesFile => Path.Combine(_root, ScriptVariablesFile.FileName);

        public string Inspect(string format) => Run("docker", ["inspect", "--format", format, ContainerName], null, TimeSpan.FromSeconds(30)).Output;

        public string ImageHistory() => Run("docker", ["history", "--no-trunc", Inspect("{{.Config.Image}}").Trim()], null, TimeSpan.FromSeconds(30)).Output;

        // What the app's first process really got, not what docker was asked for.
        public Dictionary<string, string> EnvironmentOfTheApp()
        {
            var encoded = Run("docker", ["exec", ContainerName, "sh", "-c", "base64 /proc/1/environ | tr -d '\\n'"], null, TimeSpan.FromSeconds(30)).Output.Trim();

            return Encoding.UTF8.GetString(Convert.FromBase64String(encoded)).Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(v => v.Split('=', 2)).ToDictionary(v => v[0], v => v[1]);
        }

        public string[] FilesHolding(string text) => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains(text, StringComparison.Ordinal)).ToArray();

        private bool HasVariables => Variables != null || PartVariables != null;

        private void WriteVariablesFile(DeploymentPlan plan)
        {
            if (!HasVariables || WithoutVariablesFile) return;

            var prefix = plan.Steps[^1].Actions[0].Properties[Squid.Message.Constants.SpecialVariables.Action.ScriptVariablesFilePrefix];
            var named = (Variables ?? []).Select(v => (Name: AppVariableNames.Name(v.Key), v.Value)).Concat((PartVariables ?? []).Select(v => (Name: AppVariableNames.Name(v.Key.Name, v.Key.Part), v.Value)));
            var variables = named.Select(v => new Squid.Message.Models.Deployments.Variable.VariableDto { Name = v.Name, Value = v.Value }).ToList();

            File.WriteAllBytes(VariablesFile, ScriptVariablesFile.Build(prefix, variables).Content);
        }

        public int ProjectId { get; set; } = 7000 + Random.Shared.Next(1000);

        public int EnvironmentId { get; set; } = 1;

        public void CopyIdentityOf(PublishedApp other, int environmentId)
        {
            PackageId = other.PackageId;
            ProjectId = other.ProjectId;
            EnvironmentId = environmentId;
        }

        // The deployment's two ids make the name; the same app in another environment is another container.
        public string ContainerName => $"{ContainerAppPlan.ContainerNameBase(PackageId)}-p{ProjectId}-e{EnvironmentId}";

        public string EmptyPathDirectory
        {
            get
            {
                // A PATH with the tools the script's prelude needs and no docker.
                var directory = Path.Combine(_root, "no-docker-path");

                Directory.CreateDirectory(directory);

                foreach (var tool in new[] { "base64", "tr", "cut", "sed", "head", "wc", "mktemp", "cat", "rm" })
                {
                    var source = new[] { "/usr/bin", "/bin" }.Select(d => Path.Combine(d, tool)).First(File.Exists);

                    if (!File.Exists(Path.Combine(directory, tool))) File.CreateSymbolicLink(Path.Combine(directory, tool), source);
                }

                return directory;
            }
        }

        public static (string Path, string Content)[] DockerfileApp(string content, string command = "[\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]", string healthPath = null)
        {
            var files = new List<(string, string)>
            {
                ("app/Dockerfile", $"FROM {BuiltImage}\nCOPY www /www\nEXPOSE 8080\nCMD {command}\n"),
                ("app/www/index.html", content)
            };

            if (healthPath != null) files.Add(("app/squid.yaml", $"health:\n  path: {healthPath}\n"));

            return files.ToArray();
        }

        public string Root => _root;

        public async Task<ScriptRun> DeployAsync(IDeployRecipe recipe, (string Path, string Content)[] files, string version = "1.0.0", int? healthTimeoutSeconds = null, string environmentPath = null, bool keepIdTokens = false, string installParent = null)
        {
            var scriptPath = await PrepareAsync(recipe, files, version, healthTimeoutSeconds, keepIdTokens, installParent);

            return Run("/bin/bash", [scriptPath], environmentPath, TimeSpan.FromMinutes(5), _root);
        }

        // Starts the script and returns while it runs, with the docker shim in front of the real docker so a test can stop it at a chosen point.
        public async Task<RunningScript> StartAsync(IDeployRecipe recipe, (string Path, string Content)[] files, DockerShim shim, string version = "1.0.0")
        {
            var scriptPath = await PrepareAsync(recipe, files, version, null, false, null);

            return RunningScript.Start(scriptPath, shim, _root);
        }

        public DockerShim NewShim(Action<DockerShim> configure)
        {
            var shim = new DockerShim(Path.Combine(_root, $"shim-{++_shims}"));

            configure(shim);

            return shim;
        }

        private int _shims;

        private async Task<string> PrepareAsync(IDeployRecipe recipe, (string Path, string Content)[] files, string version, int? healthTimeoutSeconds, bool keepIdTokens, string installParent)
        {
            var archive = Path.Combine(_root, $"package-{++_deployments}.zip");
            var installDir = Path.Combine(installParent ?? _root, $"install-{_deployments}");

            WriteZip(archive, files);
            ZipFile.ExtractToDirectory(archive, installDir);
            AfterExtraction?.Invoke(installDir);

            var facts = await InspectAsync(archive);
            var plan = await recipe.RenderAsync(new RecipeRenderContext { PackageId = PackageId, Facts = facts, TargetRoles = ["web"], PassesVariables = HasVariables, KeepsFiles = KeepFolder != null, HasDatabase = Database != null, Parts = Parts }, CancellationToken.None);
            var script = UseStandInServer(Substitute(plan.Steps[^1].Actions[0].Properties["Squid.Action.Script.ScriptBody"], installDir, version, healthTimeoutSeconds, keepIdTokens));
            var scriptPath = Path.Combine(_root, $"deploy-{_deployments}.sh");

            foreach (var (name, value) in Constants) script = SetConstant(script, name, value);

            await File.WriteAllTextAsync(scriptPath, script);
            WriteVariablesFile(plan);
            LastScript = script;

            return scriptPath;
        }

        private static async Task<PackageFacts> InspectAsync(string archive)
        {
            IPackageInspector[] inspectors = [new FileMarkerInspector(), new NodeInspector(), new SquidYamlInspector(), new DockerfileInspector(), new VariablesInspector(), new StackInspector(), new ComposeInspector(), new ProcfileInspector(), new NodeBuildInspector(), new SubmoduleInspector(), new WrittenFilesInspector()];

            return (await new BuiltInArchiveVerifier(new PackageInspectionService(inspectors)).VerifyAsync(archive, BuiltInPackageFormat.Zip, "pkg", CancellationToken.None)).Facts;
        }

        // The deployment's own substitution turns the two #{...} tokens into the extraction folder and the release number before the script reaches the target.
        private string Substitute(string script, string installDir, string version, int? healthTimeoutSeconds, bool keepIdTokens)
        {
            var variables = new VariableDictionary();

            variables.Set(Squid.Message.Constants.SpecialVariables.Output.Variable(ContainerAppPlan.DeployPackageStepName, Squid.Message.Constants.SpecialVariables.Action.InstallationDirectoryPath), installDir);
            variables.Set(Squid.Message.Constants.SpecialVariables.Release.Number, version);
            variables.Set(Squid.Message.Models.Publishing.PlanInputVariables.Name(Squid.Message.Models.Publishing.PlanInputNames.HostPort), AutomaticPort ? PlanInputs.AutomaticPort : HostPort.ToString());
            if (ContainerPort != null) variables.Set(Squid.Message.Models.Publishing.PlanInputVariables.Name(Squid.Message.Models.Publishing.PlanInputNames.ContainerPort), ContainerPort.ToString());
            if (KeepFolder != null) variables.Set(Squid.Message.Models.Publishing.PlanInputVariables.Name(Squid.Message.Models.Publishing.PlanInputNames.KeepFolder), KeepFolder);
            if (KnownFiles != null) variables.Set(KeptFiles.KnownVariable, KnownFiles);
            if (FilesElsewhere != null) variables.Set(KeptFiles.ElsewhereVariable, FilesElsewhere);
            if (Database != null) variables.Set(PlanInputVariables.Name(PlanInputNames.Database), Database);
            if (KnownDatabase != null) variables.Set(AppDatabase.KnownVariable, KnownDatabase);
            if (DatabaseElsewhere != null) variables.Set(AppDatabase.ElsewhereVariable, DatabaseElsewhere);
            if (ServerName != null) variables.Set(KeptFiles.ServerVariable, ServerName);

            if (!keepIdTokens)
            {
                variables.Set(Squid.Message.Constants.SpecialVariables.Project.Id, ProjectId.ToString());
                variables.Set(Squid.Message.Constants.SpecialVariables.Environment.Id, EnvironmentId.ToString());
                variables.Set(Squid.Message.Constants.SpecialVariables.Deployment.Id, $"Deployments-{_deployments}");
            }

            var expanded = VariableExpander.ExpandString(script, variables);

            if (!keepIdTokens) expanded.ShouldNotContain("#{", Case.Sensitive, "every variable in the script must have been substituted");

            expanded.ShouldNotContain(installDir, Case.Sensitive, "the extraction folder must reach the script only as Base64, never as text");

            return healthTimeoutSeconds == null ? expanded : ShortenHealthTimeout(expanded, healthTimeoutSeconds.Value);
        }

        private string UseStandInServer(string script)
        {
            if (_standInImage == null) return script;

            var original = $"SERVER_IMAGE='{StaticSiteRecipe.ServerImage}'";

            script.ShouldContain(original, Case.Sensitive, "the script no longer names the server image this test swaps for the stand-in");

            return script.Replace(original, $"SERVER_IMAGE='{_standInImage}'", StringComparison.Ordinal);
        }

        // The wait is a named constant (60 s); a test of the "never healthy" path cannot wait that long, so it shortens that one assignment, and says so if the line moved.
        private static string ShortenHealthTimeout(string script, int seconds)
        {
            var original = $"HEALTH_TIMEOUT_SECONDS={ContainerAppPlan.HealthTimeoutSeconds}";

            script.ShouldContain(original, Case.Sensitive, "the script no longer has the health timeout assignment this test shortens");

            return script.Replace(original, $"HEALTH_TIMEOUT_SECONDS={seconds}", StringComparison.Ordinal);
        }

        private static string SetConstant(string script, string name, string value)
        {
            var assignment = new System.Text.RegularExpressions.Regex($"^{name}=.*$", System.Text.RegularExpressions.RegexOptions.Multiline);

            assignment.Count(script).ShouldBe(1, $"the script no longer sets {name} exactly once");

            return assignment.Replace(script, $"{name}={value}");
        }

        private static void WriteZip(string path, IEnumerable<(string Path, string Content)> files)
        {
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

            foreach (var (entryPath, content) in files)
            {
                var entry = zip.CreateEntry(entryPath);

                // Reproducible archives give every version's files the same time; with texts of one length, nothing but the content tells two versions apart.
                entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));

                writer.Write(content);
            }
        }

        // The real server image when it is here or can be pulled quickly; otherwise a stand-in with the same command line (see the class comment).
        public async Task UseServerImageAsync()
        {
            if (Run("docker", ["image", "inspect", StaticSiteRecipe.ServerImage], null, TimeSpan.FromSeconds(30)).ExitCode == 0) return;

            if (TryRun("docker", ["pull", "--quiet", StaticSiteRecipe.ServerImage], TimeSpan.FromSeconds(25))) return;

            _standInImage = $"squid-e2e-caddy-standin-{Guid.NewGuid():N}"[..40];

            var context = Path.Combine(_root, "standin");

            Directory.CreateDirectory(context);
            await File.WriteAllTextAsync(Path.Combine(context, "caddy"), StandInCaddy);
            await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"), $"FROM {BuiltImage}\nCOPY caddy /usr/local/bin/caddy\nRUN chmod +x /usr/local/bin/caddy\n");

            var built = Run("docker", ["build", "-q", "-t", _standInImage, context], null, TimeSpan.FromMinutes(2));

            built.ExitCode.ShouldBe(0, built.Describe("the stand-in server image could not be built"));
        }

        private const string StandInCaddy = "#!/bin/sh\nroot=/srv; listen=:80\nwhile [ $# -gt 0 ]; do case \"$1\" in --root) root=\"$2\"; shift;; --listen) listen=\"$2\"; shift;; esac; shift; done\nexec httpd -f -p \"${listen#:}\" -h \"$root\"\n";

        private string _standInImage;

        private static bool TryRun(string file, IEnumerable<string> arguments, TimeSpan timeout)
        {
            try
            {
                return Run(file, arguments, null, timeout).ExitCode == 0;
            }
            catch (TimeoutException)
            {
                return false;
            }
        }

        public Task<string> GetAsync(string path) => GetAsync(HostPort, path);

        public static async Task<string> GetAsync(int port, string path)
        {
            using var response = await Http.GetAsync($"http://127.0.0.1:{port}{path}");

            response.StatusCode.ShouldBe(HttpStatusCode.OK, $"GET {path} on port {port}");

            return await response.Content.ReadAsStringAsync();
        }

        /// <summary>For a version that was just started again: the script ends when its container runs, and the program in it may need a moment more. Never for one that must have stayed online.</summary>
        public static async Task<string> GetFromRestoredAsync(int port, string path)
        {
            var deadline = DateTime.UtcNow.AddSeconds(15);

            while (true)
            {
                try
                {
                    return await GetAsync(port, path);
                }
                catch (HttpRequestException) when (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(200);
                }
            }
        }

        public bool IsRunning(string name) => Run("docker", ["inspect", "--format", "{{.State.Running}}", name], null, TimeSpan.FromSeconds(30)).Output.Trim() == "true";

        public string StartedAt() => Run("docker", ["inspect", "--format", "{{.State.StartedAt}}", ContainerName], null, TimeSpan.FromSeconds(30)).Output.Trim();

        public string[] ContainersOf()
        {
            var listed = Run("docker", ["ps", "-a", "--format", "{{.Names}}", "--filter", $"name={ContainerName}"], null, TimeSpan.FromSeconds(30));

            return listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();
        }

        /// <summary>The volumes whose label says that they are this app's.</summary>
        public string[] Volumes()
        {
            var listed = Run("docker", ["volume", "ls", "-q", "--filter", $"label=squid.app={ContainerName}"], null, TimeSpan.FromSeconds(30));

            return listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Order(StringComparer.Ordinal).ToArray();
        }

        public string[] ImageTags()
        {
            var listed = Run("docker", ["images", ContainerName, "--format", "{{.Tag}}"], null, TimeSpan.FromSeconds(30));

            return listed.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        public void Dispose()
        {
            foreach (var name in ContainersOf().Concat([ContainerName, ContainerName + "-candidate", ContainerName + "-previous"]).Distinct())
                Run("docker", ["rm", "-f", name], null, TimeSpan.FromSeconds(60));

            Run("docker", ["network", "rm", ContainerName], null, TimeSpan.FromSeconds(60));

            foreach (var volume in KeepFolder == null ? [] : Volumes()) Run("docker", ["volume", "rm", volume], null, TimeSpan.FromSeconds(60));

            foreach (var volume in Database == null ? [] : new[] { "data", "backups" }) Run("docker", ["volume", "rm", $"{DatabaseContainer}-{volume}"], null, TimeSpan.FromSeconds(60));

            foreach (var image in Run("docker", ["images", "--filter", $"reference={ContainerName}.*", "--format", "{{.Repository}}:{{.Tag}}"], null, TimeSpan.FromSeconds(30)).Output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                Run("docker", ["rmi", "-f", image], null, TimeSpan.FromSeconds(60));

            // By name, not by id: another test may have an image with the same content.
            foreach (var tag in ImageTags())
                Run("docker", ["rmi", "-f", $"{ContainerName}:{tag}"], null, TimeSpan.FromSeconds(60));

            if (_standInImage != null) Run("docker", ["rmi", "-f", _standInImage], null, TimeSpan.FromSeconds(60));

            try
            {
                Directory.Delete(_root, recursive: true);
            }
            catch (IOException)
            {
                // best effort: a temp folder left behind is harmless
            }
        }
    }

    public sealed record ScriptRun(int ExitCode, string Output)
    {
        public string Describe(string message) => $"{message}\n--- exit code {ExitCode}, output ---\n{Output}";
    }

    protected static ScriptRun Run(string file, IEnumerable<string> arguments, string pathOverride, TimeSpan timeout, string workingDirectory = null)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };

        if (workingDirectory != null) info.WorkingDirectory = workingDirectory;

        foreach (var argument in arguments) info.ArgumentList.Add(argument);

        if (pathOverride != null) info.Environment["PATH"] = pathOverride;

        using var process = Process.Start(info)!;
        var output = new StringBuilder();

        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();

        if (!process.WaitForExit((int)timeout.TotalMilliseconds))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"'{file} {string.Join(' ', arguments)}' did not finish within {timeout}. Output so far:\n{output}");
        }

        process.WaitForExit();

        lock (output) return new ScriptRun(process.ExitCode, output.ToString());
    }

    /// <summary>
    /// A stand-in for the <c>docker</c> command that runs the real one and then, on request, stops the container it just started and/or pauses itself so the test can signal the
    /// script at an exact point of the swap. It is a test tool only: the production script has no hook for it.
    /// </summary>
    protected sealed class DockerShim
    {
        private readonly string _directory;

        public DockerShim(string directory)
        {
            _directory = directory;

            Directory.CreateDirectory(Path.Combine(directory, "bin"));
            Directory.CreateDirectory(Path.Combine(directory, "state"));

            var path = Path.Combine(directory, "bin", "docker");

            File.WriteAllText(path, Script);
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        /// <summary>Pause (sleep) after the Nth call of this docker subcommand has finished.</summary>
        public string PauseAfter { get; set; }

        public int PauseNth { get; set; } = 1;

        /// <summary>Stop the container the Nth <c>docker run</c> started, right after it started.</summary>
        public int? StopAfterRun { get; set; }

        /// <summary>More arguments for every <c>docker run</c>. SHIM_RUN tells the container which run it is, counted from 1.</summary>
        public string RunArguments { get; set; }

        /// <summary>Which reading of a container's restart count fails, counted from 1.</summary>
        public int? FailRestartCount { get; set; }

        /// <summary>The state of a container never says that it ran out of memory, as after Docker has started it again.</summary>
        public bool ForgetsMemory { get; set; }

        /// <summary>What happens before Docker answers with its events, as a line of bash.</summary>
        public string BeforeEvents { get; set; }

        /// <summary>Nobody reads the script's output any more once it is paused, as after a lost connection.</summary>
        public bool LosesItsReader { get; set; }

        /// <summary>Which builder <c>docker build</c> uses: false is the older one, which prints what a build prints as it is.</summary>
        public bool BuildKit { get; set; } = true;

        /// <summary>The arguments of every docker command the script ran, one command a line.</summary>
        public string Arguments => File.ReadAllText(Path.Combine(_directory, "state", "arguments"));

        public string PausedMarker => Path.Combine(_directory, "state", "paused");

        public IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string>
        {
            ["PATH"] = Path.Combine(_directory, "bin") + ":" + System.Environment.GetEnvironmentVariable("PATH"),
            ["DOCKER_BUILDKIT"] = BuildKit ? "1" : "0",
            ["SHIM_REAL_DOCKER"] = RealDocker(),
            ["SHIM_STATE"] = Path.Combine(_directory, "state"),
            ["SHIM_PAUSE_AFTER"] = PauseAfter ?? string.Empty,
            ["SHIM_PAUSE_NTH"] = PauseNth.ToString(),
            ["SHIM_STOP_AFTER_RUN"] = StopAfterRun?.ToString() ?? string.Empty,
            ["SHIM_RUN_ARGUMENTS"] = RunArguments ?? string.Empty,
            ["SHIM_FAIL_RESTART_COUNT"] = FailRestartCount?.ToString() ?? string.Empty,
            ["SHIM_FORGETS_MEMORY"] = ForgetsMemory ? "1" : string.Empty,
            ["SHIM_BEFORE_EVENTS"] = BeforeEvents ?? string.Empty
        };

        private static string RealDocker() => Run("/bin/bash", ["-c", "command -v docker"], null, TimeSpan.FromSeconds(10)).Output.Trim();

        private const string Script = "#!/bin/bash\nreal=\"$SHIM_REAL_DOCKER\"\nsub=\"$1\"\nstate=\"$SHIM_STATE\"\necho \"$*\" >> \"$state/arguments\"\ncount=\"$state/$sub.count\"\nn=$(( $(cat \"$count\" 2>/dev/null || echo 0) + 1 ))\necho \"$n\" > \"$count\"\nif [ \"$sub\" = run ]; then shift; set -- run --env \"SHIM_RUN=$n\" $SHIM_RUN_ARGUMENTS \"$@\"; fi\nif [ \"$sub\" = inspect ] && [ \"$3\" = '{{.RestartCount}}' ]; then\n  echo >> \"$state/restart-counts\"\n  if [ \"$(( $(wc -l < \"$state/restart-counts\") ))\" = \"$SHIM_FAIL_RESTART_COUNT\" ]; then exit 1; fi\nfi\nif [ \"$sub\" = events ]; then eval \"$SHIM_BEFORE_EVENTS\"; fi\nif [ \"$sub\" = inspect ] && [ -n \"$SHIM_FORGETS_MEMORY\" ]; then\n  set -- \"${@//\\{\\{.State.OOMKilled\\}\\}/false}\"\nfi\n\"$real\" \"$@\"\ncode=$?\nif [ \"$sub\" = run ] && [ -n \"$SHIM_STOP_AFTER_RUN\" ] && [ \"$n\" = \"$SHIM_STOP_AFTER_RUN\" ]; then\n  name=\"\"; prev=\"\"\n  for a in \"$@\"; do if [ \"$prev\" = --name ]; then name=\"$a\"; fi; prev=\"$a\"; done\n  \"$real\" stop \"$name\" >/dev/null 2>&1\nfi\nif [ -n \"$SHIM_PAUSE_AFTER\" ] && [ \"$sub\" = \"$SHIM_PAUSE_AFTER\" ] && [ \"$n\" = \"$SHIM_PAUSE_NTH\" ]; then\n  : > \"$state/paused\"\n  exec sleep 300\nfi\nexit $code\n";
    }

    /// <summary>A script started in the background: it can be waited for, or signalled while it sits at the shim's pause.</summary>
    protected sealed class RunningScript
    {
        private readonly Process _process;
        private readonly StringBuilder _output = new();
        private readonly DockerShim _shim;

        private const string ReadUntilPaused = "exec /bin/bash \"$0\" > >(cat <&0 >/dev/null & cat=$!; while [ ! -e \"$1\" ] && kill -0 $cat 2>/dev/null; do sleep 0.1; done; kill $cat 2>/dev/null) 2>&1";

        private RunningScript(Process process, DockerShim shim)
        {
            _process = process;
            _shim = shim;
        }

        public string Output
        {
            get
            {
                lock (_output) return _output.ToString();
            }
        }

        public static RunningScript Start(string scriptPath, DockerShim shim, string workingDirectory)
        {
            var info = new ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workingDirectory };

            // The script takes the place of this shell, so signals reach it all the same.
            if (shim.LosesItsReader) foreach (var argument in new[] { "-c", ReadUntilPaused, scriptPath, shim.PausedMarker }) info.ArgumentList.Add(argument);
            else info.ArgumentList.Add(scriptPath);

            foreach (var (key, value) in shim.Environment) info.Environment[key] = value;

            var process = Process.Start(info)!;
            var running = new RunningScript(process, shim);

            process.OutputDataReceived += (_, e) => { lock (running._output) running._output.AppendLine(e.Data); };
            process.ErrorDataReceived += (_, e) => { lock (running._output) running._output.AppendLine(e.Data); };
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            return running;
        }

        public async Task<ScriptRun> WaitForExitAsync()
        {
            if (!await Task.Run(() => _process.WaitForExit(300_000))) throw new TimeoutException($"The script did not end. Output:\n{Output}");

            WaitForTheRestOfTheOutput();

            return new ScriptRun(_process.ExitCode, Output);
        }

        public async Task WaitUntilPausedAsync()
        {
            var deadline = DateTime.UtcNow.AddMinutes(3);

            while (!File.Exists(_shim.PausedMarker))
            {
                if (_process.HasExited) throw new InvalidOperationException($"The script ended before reaching the pause point. Output:\n{Output}");
                if (DateTime.UtcNow > deadline) throw new TimeoutException($"The script did not reach the pause point (docker {_shim.PauseAfter} #{_shim.PauseNth}). Output:\n{Output}");

                await Task.Delay(100);
            }
        }

        /// <summary>SIGTERM to the script and to the paused command under it, as a stopping agent would; the script's trap then runs.</summary>
        public ScriptRun Terminate() => Signal("TERM", children: true);

        /// <summary>SIGTERM to the script alone, as a stopped SSH deployment sends it: what the script started, it has to end itself.</summary>
        public ScriptRun TerminateTheScriptAlone() => Signal("TERM", children: false);

        /// <summary>SIGKILL to the script and the paused command: nothing can trap it, so only the next run can put things right.</summary>
        public ScriptRun Kill() => Signal("KILL", children: true);

        // The output ends when the last process that writes to it has ended; one that was left behind would keep this waiting for ever.
        private void WaitForTheRestOfTheOutput()
        {
            if (!Task.Run(_process.WaitForExit).Wait(TimeSpan.FromSeconds(60)))
                throw new TimeoutException($"The script ended, and after 60 seconds something it started still held its output open. Running now:\n{Run("/bin/ps", ["-eo", "pid,ppid,etime,args"], null, TimeSpan.FromSeconds(10)).Output}\nOutput of the script:\n{Output}");
        }

        private ScriptRun Signal(string signal, bool children)
        {
            var pid = _process.Id.ToString();

            if (signal == "TERM") Run("/bin/kill", ["-TERM", pid], null, TimeSpan.FromSeconds(10));
            if (children) Run("/usr/bin/pkill", [$"-{signal}", "-P", pid], null, TimeSpan.FromSeconds(10));
            if (signal == "KILL") Run("/bin/kill", ["-KILL", pid], null, TimeSpan.FromSeconds(10));

            if (!_process.WaitForExit(120_000)) throw new TimeoutException($"The script did not end after SIG{signal}. Output:\n{Output}");

            WaitForTheRestOfTheOutput();

            return new ScriptRun(_process.ExitCode, Output);
        }
    }

    // Rule 12.8: a port the OS hands out, never a hard-coded one.
    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();

        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
