using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Text;
using Autofac;
using Mediator.Net;
using Microsoft.AspNetCore.Http;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Deployments.Rollback;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.Storage;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.PackageStorage;
using Squid.Message.Enums.Apps;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Shouldly;
using Xunit;
using Xunit.Abstractions;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.Deployments.Publishing;

/// <summary>
/// Fidelity tier: HIGH. What a person does on the Apps page, from the first upload to going back: the archive is pushed to the real package store, published to one server by the
/// real app service, run by the real <c>DeploymentTaskExecutor</c>, and every script the executor hands the server runs under real bash against the real Docker daemon, from the
/// package file the executor delivered. What it prints goes back through the pipeline, so the address and the failure reasons read here are the ones the page shows. Only the
/// Tentacle in between is replaced. Skipped when there is no Docker, no bash, or on Windows.
/// </summary>
[Trait("Category", "PublishRecipeDockerE2E")]
[Collection(PublishCollections.Pipeline)]
public class AppLifecycleDockerE2ETests : IClassFixture<DeploymentPipelineFixture<AppLifecycleDockerE2ETests>>, IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly DeploymentPipelineFixture<AppLifecycleDockerE2ETests> _fixture;
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"squid-e2e-app-{Guid.NewGuid():N}");
    private readonly string _packageId = $"e2e-{Guid.NewGuid():N}"[..16];

    private int _spaceId;
    private int _serverId;

    public AppLifecycleDockerE2ETests(DeploymentPipelineFixture<AppLifecycleDockerE2ETests> fixture, ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        _fixture.ExecutionCapture.Clear();

        if (_spaceId > 0) RemoveContainers();
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private void RemoveContainers()
    {
        var name = ContainerAppPlan.ContainerNameBase(_packageId);

        foreach (var container in Lines(Run("docker", "ps", "-a", "--format", "{{.Names}}", "--filter", $"name={name}"))) Run("docker", "rm", "-f", container);
        foreach (var image in Lines(Run("docker", "images", "--format", "{{.Repository}}:{{.Tag}}", "--filter", $"reference={name}*"))) Run("docker", "rmi", "-f", image);
    }

    [Theory]
    [InlineData("static-site")]
    [InlineData("dockerfile")]
    public async Task AnApp_GoesOnline_IsReplaced_SurvivesABrokenVersion_AndGoesBack(string kind)
    {
        if (!DockerHost.IsUsable()) return;

        await SeedAsync();
        UseRealScripts();

        await PushAsync(Project(kind, "version one"), "1.0.0");
        await PushAsync(Project(kind, "version two"), "1.0.1");
        await PushAsync(BrokenProject(kind), "1.0.2");

        var first = await PublishAsync(new PublishAppCommand { SpaceId = _spaceId, Name = "My shop", MachineId = _serverId, PackageId = _packageId, Version = "1.0.0" });

        await RunAsync(first.TaskId);

        var online = await AppAsync(first.ProjectId, "after version 1");

        online.Status.ShouldBe(AppStatus.Online);
        online.Kind.ShouldBe(kind);
        online.Address.ShouldNotBeNull();
        (await Http.GetStringAsync(online.Address)).ShouldBe("version one", online.Address);

        var second = await PublishAsync(NewVersion(first.ProjectId, "1.0.1"));

        await RunAsync(second.TaskId);

        var replaced = await AppAsync(first.ProjectId, "after version 2");

        replaced.Address.ShouldBe(online.Address, "a new version keeps the address");
        (await Http.GetStringAsync(online.Address)).ShouldBe("version two");

        var third = await PublishAsync(NewVersion(first.ProjectId, "1.0.2"));

        await Should.ThrowAsync<DeploymentScriptException>(() => RunAsync(third.TaskId));

        var attention = await AppAsync(first.ProjectId, "after a broken version 3");

        attention.Status.ShouldBe(AppStatus.NeedsAttention);
        attention.Version.ShouldBe("1.0.1");
        attention.Problem.ShouldSatisfyAllConditions(p => p.Version.ShouldBe("1.0.2"), p => p.Code.ShouldBe(kind == "dockerfile" ? PublishFailureCodes.ExitedAtStart : PublishFailureCodes.ErrorStatus));
        (await Http.GetStringAsync(online.Address)).ShouldBe("version two", "the version that was online still answers");

        var earlier = attention.Versions.Single(v => v.CanGoBackTo);

        earlier.Version.ShouldBe("1.0.0");

        var rollback = await _fixture.Run<IRollbackService, int>(async s => (await s.RollbackDeploymentAsync(new RollbackDeploymentCommand { SpaceId = _spaceId, ProjectId = first.ProjectId, EnvironmentId = attention.EnvironmentId!.Value, ReleaseId = earlier.ReleaseId, SpecificMachineIds = attention.Servers.Select(m => m.Id.ToString()).ToList() })).TaskId);

        await RunAsync(rollback);

        var back = await AppAsync(first.ProjectId, "after going back to version 1");

        back.Status.ShouldBe(AppStatus.Online);
        back.Version.ShouldBe("1.0.0");
        back.Address.ShouldBe(online.Address);
        (await Http.GetStringAsync(online.Address)).ShouldBe("version one");
    }

    [Theory]
    [InlineData("static-site", "flat.zip")]
    [InlineData("static-site", "wrapped-by-macos.zip")]
    [InlineData("static-site", "flat.tar.gz")]
    [InlineData("static-site", "wrapped-by-macos.tgz")]
    [InlineData("dockerfile", "flat.zip")]
    [InlineData("dockerfile", "wrapped-by-macos.zip")]
    [InlineData("dockerfile", "flat.tar.gz")]
    [InlineData("dockerfile", "wrapped-by-macos.tgz")]
    public async Task EveryArchiveOfAProject_GoesOnline(string kind, string archive)
    {
        if (!DockerHost.IsUsable()) return;

        await SeedAsync();
        UseRealScripts();

        var zip = archive.EndsWith(".zip", StringComparison.Ordinal);
        var files = archive.StartsWith("flat", StringComparison.Ordinal) ? ProjectFiles(kind, archive) : PackedByMacOs(ProjectFiles(kind, archive), zip);

        await PushAsync(zip ? Archive(files) : TarGz(files), "1.0.0", archive[archive.IndexOf('.')..]);

        await GoesOnlineAsync(new PublishAppCommand { SpaceId = _spaceId, Name = "My shop", MachineId = _serverId, PackageId = _packageId, Version = "1.0.0" }, kind, archive);
    }

    [Theory]
    [InlineData("several stages and ports", "FROM busybox AS build\nRUN mkdir /out && echo built > /out/index.html\nFROM busybox\nCOPY --from=build /out /www\nEXPOSE 8080 9090\nCMD [\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]\n", null)]
    [InlineData("a build argument with a default", "FROM busybox\nARG WORD=built\nRUN mkdir /www && echo $WORD > /www/index.html\nEXPOSE 8080\nCMD [\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]\n", null)]
    [InlineData("no port named, the person gives it", "FROM busybox\nRUN mkdir /www && echo built > /www/index.html\nCMD [\"httpd\",\"-f\",\"-p\",\"3000\",\"-h\",\"/www\"]\n", 3000)]
    [InlineData("slow to start", "FROM busybox\nRUN mkdir /www && echo built > /www/index.html\nEXPOSE 8080\nCMD [\"sh\",\"-c\",\"sleep 15; exec httpd -f -p 8080 -h /www\"]\n", null)]
    public async Task EveryShapeOfDockerfile_GoesOnline(string shape, string dockerfile, int? port)
    {
        if (!DockerHost.IsUsable()) return;

        await SeedAsync();
        UseRealScripts();
        await PushAsync(Archive(("Dockerfile", dockerfile)), "1.0.0");

        await GoesOnlineAsync(new PublishAppCommand { SpaceId = _spaceId, Name = "My shop", MachineId = _serverId, PackageId = _packageId, Version = "1.0.0", ContainerPort = port }, shape, "built\n");
    }

    [Fact]
    public async Task TwoVersionsPublishedAtOnce_LeaveOneOfThemOnline_AndThePageSaysWhich()
    {
        if (!DockerHost.IsUsable()) return;

        await SeedAsync();
        UseRealScripts();
        await PushAsync(Project("dockerfile", "version one"), "1.0.0");
        await PushAsync(Project("dockerfile", "version two"), "1.0.1");
        await PushAsync(Project("dockerfile", "version three"), "1.0.2");

        var first = await PublishAsync(new PublishAppCommand { SpaceId = _spaceId, Name = "My shop", MachineId = _serverId, PackageId = _packageId, Version = "1.0.0" });

        await RunAsync(first.TaskId);

        var second = await PublishAsync(NewVersion(first.ProjectId, "1.0.1"));
        var third = await PublishAsync(NewVersion(first.ProjectId, "1.0.2"));

        await Task.WhenAll(RunAsync(second.TaskId), RunAsync(third.TaskId));

        var app = await AppAsync(first.ProjectId, "after two versions at once");
        var waiting = app.Versions.Where(v => v.State == TaskState.Pending).ToList();

        waiting.Count.ShouldBeLessThanOrEqualTo(1, "one of the two must have run");

        // The one that found the place taken waits in the queue; the background job that takes it up again is this second run.
        foreach (var version in waiting) await RunAsync(version.TaskId!.Value);

        app = await AppAsync(first.ProjectId, "after the one that waited");

        app.Status.ShouldBe(AppStatus.Online);
        app.Versions.ShouldAllBe(v => v.State == TaskState.Success, "neither publish may be lost");
        (await Http.GetStringAsync(app.Address)).ShouldBe(app.Version == "1.0.1" ? "version two" : "version three");
        Lines(Run("docker", "ps", "-a", "--format", "{{.Names}}", "--filter", $"name={ContainerAppPlan.ContainerNameBase(_packageId)}")).Length.ShouldBe(1, "no copy of the other version is left running");
    }

    // Nobody gives a port and the project's code has one of its own, whatever PORT says. Only who asks is replaced: the run, the publishes, the scripts and the build are the real ones.
    [Fact]
    public async Task AnAppWithAPortFixedInItsCode_GoesOnlineByItself()
    {
        if (!DockerHost.IsUsable()) return;

        await SeedAsync();
        UseRealScripts();
        await PushAsync(Archive(("package.json", """{"name":"fixed","scripts":{"start":"node server.js"}}"""), ("server.js", "require('http').createServer((q, s) => s.end('up')).listen(4000, '0.0.0.0')")), "1.0.0");

        var run = await AsRunAsync<IAppSetupService, AppSetupDto>(s => s.StartAsync(new StartAppSetupCommand { SpaceId = _spaceId, Name = "My shop", MachineId = _serverId, PackageId = _packageId, Version = "1.0.0" }, CancellationToken.None));

        var first = await PublishedByAsync(run.Id);
        await Should.ThrowAsync<DeploymentScriptException>(() => RunAsync(first.Attempt.TaskId!.Value));
        await AdvanceAsync(run.Id);

        var second = await PublishedByAsync(run.Id);
        second.Attempt.Number.ShouldBe(2, $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        await RunAsync(second.Attempt.TaskId!.Value);
        await AdvanceAsync(run.Id);

        var over = AppSetupProjection.Describe(await StateAsync(run.Id));
        over.Status.ShouldBe(AppSetupStatus.Succeeded, $"{over.ResultCode} {over.ResultDetail}");
        over.Repairs.Select(r => (r.Changed, r.From, r.To)).ShouldBe([("container_port", "3000", "4000")]);

        var app = await AppAsync(second.Run.ProjectId!.Value, "after the repair");
        app.Status.ShouldBe(AppStatus.Online);
        (await Http.GetStringAsync(app.Address)).ShouldBe("up");
    }

    // What the queue and the end of a deployment do on a server: the run goes on.
    private async Task AdvanceAsync(int runId)
    {
        var state = await StateAsync(runId);

        if (state.Attempt?.TaskId is { } taskId) await _fixture.Run<IAppSetupMaintenance>(m => m.ContinueAfterTaskAsync(taskId, CancellationToken.None));

        await AsRunAsync<IAppSetupRunner, bool>(async r =>
        {
            await r.AdvanceAsync(runId, CancellationToken.None);

            return true;
        });
    }

    private async Task<AppSetupState> PublishedByAsync(int runId)
    {
        await AdvanceAsync(runId);

        var state = await StateAsync(runId);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, $"{state.Run.ResultCode} {state.Run.ResultDetail}");

        return state;
    }

    private Task<AppSetupState> StateAsync(int runId) => _fixture.Run<IAppSetupDataProvider, AppSetupState>(d => d.FindAsync(runId, CancellationToken.None));

    private Task<TResult> AsRunAsync<TService, TResult>(Func<TService, Task<TResult>> work) => _fixture.Run(work, builder =>
    {
        builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>().SingleInstance();
        builder.RegisterType<Squid.Api.Errors.SquidRefusalReader>().As<Squid.Core.Services.Errors.IRefusalReader>().SingleInstance();
        builder.RegisterType<TheServerItself>().As<IActingPersonReader>().As<IActingPersonRunner>().InstancePerLifetimeScope();
    });

    // A run asks again who it is for before it publishes. The integration tests of the runs hold that; here there is no account.
    private sealed class TheServerItself(IMediator mediator) : IActingPersonReader, IActingPersonRunner
    {
        public ActingPerson Current(int spaceId) => new(Squid.Message.Constants.CurrentUsers.InternalUser.Id, spaceId, null, 1);

        public Task<T> RunAsync<T>(ActingPerson person, Func<IMediator, CancellationToken, Task<T>> work, CancellationToken ct) => work(mediator, ct);
    }

    private async Task GoesOnlineAsync(PublishAppCommand command, string what, string content)
    {
        var published = await PublishAsync(command);

        await RunAsync(published.TaskId);

        var app = await AppAsync(published.ProjectId, what);

        app.Status.ShouldBe(AppStatus.Online, what);
        (await Http.GetStringAsync(app.Address)).ShouldBe(content, what);
    }

    private PublishAppCommand NewVersion(int projectId, string version) => new() { SpaceId = _spaceId, ProjectId = projectId, PackageId = _packageId, Version = version };

    private Task<PublishAppResponseData> PublishAsync(PublishAppCommand command) => _fixture.Run<IAppPublishService, PublishAppResponseData>(s => s.PublishAsync(command, CancellationToken.None), builder => builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>().SingleInstance());

    // macOS has neither `ip` nor `hostname -I`, so the script cannot tell the machine's address there; on Linux, where servers run, the address it reports is what is under test.
    private static string KnownHost() => OperatingSystem.IsMacOS() ? ",\"Host\":\"127.0.0.1\"" : string.Empty;

    private Task RunAsync(int taskId) => _fixture.Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None));

    private async Task<AppDetailDto> AppAsync(int projectId, string moment)
    {
        var app = await _fixture.Run<IAppQueryService, AppDetailDto>(s => s.GetAppAsync(_spaceId, projectId, CancellationToken.None));

        _output.WriteLine($"{moment}: {app.Status}, version {app.Version} at {app.Address}, problem {app.Problem?.Code ?? "none"} {app.Problem?.Detail}; GET / -> \"{(app.Address == null ? "" : await Http.GetStringAsync(app.Address))}\"");

        return app;
    }

    // The deploy-package step unpacks the file the executor delivered, as the Tentacle's Calamari does; every other script runs as it is.
    private void UseRealScripts()
    {
        _fixture.ExecutionCapture.ResultFactory = request => request.CalamariCommand == "deploy-package" ? Unpack(request) : RunScript(request);
    }

    private ScriptExecutionResult Unpack(ScriptExecutionRequest request)
    {
        var folder = Path.Combine(_root, $"unpacked-{Guid.NewGuid():N}");

        var package = request.PackageReferences.Single().LocalPath;

        if (package.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ZipFile.ExtractToDirectory(package, folder);
        else UntarGz(package, folder);

        return new ScriptExecutionResult { Success = true, LogLines = [$"##squid[setVariable name='Squid.Action.Package.InstallationDirectoryPath' value='{folder}']"] };
    }

    private static void UntarGz(string package, string folder)
    {
        Directory.CreateDirectory(folder);

        using var gzip = new GZipStream(File.OpenRead(package), CompressionMode.Decompress);

        TarFile.ExtractToDirectory(gzip, folder, overwriteFiles: false);
    }

    private ScriptExecutionResult RunScript(ScriptExecutionRequest request)
    {
        var path = Path.Combine(_root, $"script-{Guid.NewGuid():N}.sh");

        File.WriteAllText(path, request.ScriptBody);

        var (exitCode, output) = Run("/bin/bash", path);

        if (exitCode != 0) _output.WriteLine(output);

        return new ScriptExecutionResult { Success = exitCode == 0, ExitCode = exitCode, LogLines = output.Split('\n').ToList() };
    }

    private static byte[] Project(string kind, string content) => Archive(ProjectFiles(kind, content).Select(f => ($"app/{f.Name}", f.Text)).ToArray());

    private static (string Name, string Text)[] ProjectFiles(string kind, string content) => kind == "dockerfile"
        ? [("Dockerfile", "FROM busybox\nCOPY www /www\nEXPOSE 8080\nCMD [\"httpd\",\"-f\",\"-p\",\"8080\",\"-h\",\"/www\"]\n"), ("www/index.html", content)]
        : [("index.html", content)];

    // One folder around everything, and what Finder's zip or macOS's tar adds beside the real files.
    private static (string Name, string Text)[] PackedByMacOs((string Name, string Text)[] files, bool zip) =>
    [
        ("My project/.DS_Store", "x"),
        .. zip ? files.Select(f => ($"__MACOSX/My project/._{f.Name}", "x")) : [("._My project", "x"), ("My project/._index.html", "x")],
        .. files.Select(f => ($"My project/{f.Name}", f.Text))
    ];

    private static byte[] TarGz((string Name, string Text)[] files)
    {
        using var buffer = new MemoryStream();

        using (var tar = new TarWriter(new GZipStream(buffer, CompressionLevel.Fastest, leaveOpen: true)))
        {
            foreach (var (name, text) in files) tar.WriteEntry(new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = new MemoryStream(Encoding.UTF8.GetBytes(text)) });
        }

        return buffer.ToArray();
    }

    // An app that stops as soon as it starts, and a site whose page to check does not exist.
    private static byte[] BrokenProject(string kind) => kind == "dockerfile"
        ? Archive(("app/Dockerfile", "FROM busybox\nEXPOSE 8080\nCMD [\"sh\",\"-c\",\"exit 3\"]\n"))
        : Archive(("site/index.html", "version three"), ("site/squid.yaml", "health:\n  path: /missing\n"));

    // One fixed time for every entry, as uploads packed in the browser have.
    private static byte[] Archive(params (string Name, string Text)[] files)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (name, text) in files)
            {
                var entry = zip.CreateEntry(name);

                entry.LastWriteTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);

                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));

                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    private Task PushAsync(byte[] bytes, string version, string extension = ".zip")
    {
        var push = new PushBuiltInPackageCommand { SpaceId = _spaceId, FileName = $"{_packageId}.{version}{extension}", Version = version, Content = new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length };

        return _fixture.Run<IBuiltInPackagePushService, PushBuiltInPackageResponseData>(s => s.PushAsync(push, CancellationToken.None));
    }

    private async Task SeedAsync()
    {
        await _fixture.Run<IPackageStoreService>(async s =>
        {
            var created = await s.CreateAsync(new CreatePackageStoreCommand { Name = $"E2E {Guid.NewGuid():N}"[..20], Kind = "FileSystem", Properties = new Dictionary<string, string> { ["Root"] = Path.Combine(_root, "store") } }, CancellationToken.None);

            await s.SetDefaultAsync(created.Id, CancellationToken.None);
        });

        await _fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var slug = $"e2e{Guid.NewGuid():N}"[..12];
            var space = new Squid.Core.Persistence.Entities.Deployments.Space { Name = slug, Slug = slug, Json = "{}" };

            await repository.InsertAsync(space);
            await unitOfWork.SaveChangesAsync();

            _spaceId = space.Id;

            var environment = new Environment { Name = "Production", Slug = $"production-{slug}", SpaceId = _spaceId };
            var lifecycle = new Lifecycle { Name = "Default", Slug = $"default-{slug}", SpaceId = _spaceId };

            await repository.InsertAsync(new ProjectGroup { Name = "Apps", Slug = $"apps-{slug}", Description = "Apps", SpaceId = _spaceId });
            await repository.InsertAsync(environment);
            await repository.InsertAsync(lifecycle);
            await unitOfWork.SaveChangesAsync();

            var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = "All", SortOrder = 0 };
            var server = new Machine { Name = $"web-{slug}", Slug = $"web-{slug}", Roles = DeploymentTargetFinder.SerializeRoles(["web"]), EnvironmentIds = DeploymentTargetFinder.SerializeIds([environment.Id]), SpaceId = _spaceId, Endpoint = $$"""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-{{slug}}","Thumbprint":"E2E-APP-{{slug}}"{{KnownHost()}}}""" };

            await repository.InsertAsync(phase);
            await repository.InsertAsync(server);
            await unitOfWork.SaveChangesAsync();

            _serverId = server.Id;

            await repository.InsertAsync(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environment.Id, TargetType = LifecyclePhaseEnvironmentTargetType.Optional });
            await unitOfWork.SaveChangesAsync();
        });

        await _fixture.Run<IBuiltInFeedProvisioner>(p => p.EnsureAsync(_spaceId, CancellationToken.None));
    }

    private static string[] Lines((int ExitCode, string Output) run) => run.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static (int ExitCode, string Output) Run(string file, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(file, arguments) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true })!;
        var output = new StringBuilder();

        process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Close();

        if (!process.WaitForExit(300_000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"'{file} {string.Join(' ', arguments)}' did not finish. Output so far:\n{output}");
        }

        process.WaitForExit();

        lock (output) return (process.ExitCode, output.ToString());
    }
}
