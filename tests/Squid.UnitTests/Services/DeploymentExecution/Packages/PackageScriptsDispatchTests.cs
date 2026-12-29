using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Common;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Ssh.Rendering;
using Squid.Core.Services.DeploymentExecution.Tentacle.Rendering;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Publishing;
using Environment = System.Environment;
using Squid.Message.Models.Deployments.Release;

namespace Squid.UnitTests.Services.DeploymentExecution.Packages;

/// <summary>What is sent to a target for a "Deploy a Package" step, from the step's own properties through the real handler, renderers and payload builder.</summary>
public sealed class PackageScriptsDispatchTests : IDisposable
{
    private const string RunPackageScripts = SpecialVariables.Action.PackageRunScripts;

    private readonly string _folder = Directory.CreateTempSubdirectory("squid-package-scripts-").FullName;

    // Recorded before a step could leave the package's scripts out. An ordinary Deploy project has to send exactly this, also with a package that has such scripts.
    [Theory]
    [InlineData("ssh", "web.nupkg", "00bfee48994cf7d4082fff53ee8d357f2d9a11bbda31fe24010acef95ccf0a6e")]
    [InlineData("ssh", "web.tar.gz", "64a33b6d3f1d8fb4e44c1a7c18d44e225feceb5b1a6770fcf576a8c33f966fbf")]
    [InlineData("listening", "web.nupkg", "0a75d601523cb7436483ab99690ac8fcd91bdc90f345c4c780ec3f89f47308df")]
    [InlineData("polling", "web.nupkg", "0a75d601523cb7436483ab99690ac8fcd91bdc90f345c4c780ec3f89f47308df")]
    [InlineData("listening on Windows", "web.nupkg", "01f78f4ce4398a9b7270180d25f355aa40b887b0bfa34205720ae1439f7f0bb7")]
    public async Task AnOrdinaryStep_SendsTheScriptItAlwaysSent(string target, string archive, string sha256)
    {
        var sent = await SendAsync(target, Archive(archive, "PreDeploy.sh", "PostDeploy.ps1", "app.js"));

        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sent.Script))).ToLowerInvariant().ShouldBe(sha256);
        sent.Request.Variables.ShouldNotContain(v => v.Name.Contains("RunPackageScripts"));
    }

    [Theory]
    [InlineData("ssh")]
    [InlineData("listening")]
    [InlineData("listening on Windows")]
    public async Task AStepThatSaysTrue_IsAnOrdinaryStep(string target)
    {
        var archive = Archive("web.nupkg", "PreDeploy.sh");
        var ordinary = await SendAsync(target, archive);
        var said = await SendAsync(target, archive, (RunPackageScripts, "True"));

        said.Script.ShouldBe(ordinary.Script);
        said.Request.Variables.Select(v => (v.Name, v.Value)).ShouldBe(ordinary.Request.Variables.Select(v => (v.Name, v.Value)));
    }

    [Theory]
    [InlineData("False")]
    [InlineData("false")]
    public async Task OverSsh_LeavingThemOut_TakesOutTheirCallsAndNothingElse(string value)
    {
        var archive = Archive("web.nupkg", "PreDeploy.sh", "PostDeploy.sh");
        var ordinary = (await SendAsync("ssh", archive)).Script;
        var start = ordinary.IndexOf("if [ -f \"PreDeploy.sh\" ]", StringComparison.Ordinal);
        var end = ordinary.IndexOf("write_installed_marker\n", start, StringComparison.Ordinal);

        (await SendAsync("ssh", archive, (RunPackageScripts, value))).Script.ShouldBe(ordinary[..start] + "\n" + ordinary[end..]);
    }

    // Asked in one case only: the step leaves scripts out, and there may be some. Everything else is sent as it always was.
    [Theory]
    [InlineData("web.nupkg", "PreDeploy.sh", "False", "Versioned", true)]
    [InlineData("web.zip", "./postdeploy.PS1", "False", "Versioned", true)]
    [InlineData("web.nupkg", "app/PreDeploy.sh", "False", "Versioned", false)]
    [InlineData("web.nupkg", "PreDeploy.sh/readme.txt", "False", "Versioned", false)]
    [InlineData("web.nupkg", "app.js", "False", "Versioned", false)]
    [InlineData("web.nupkg", "app.js", "False", "Custom", true)]
    [InlineData("web.nupkg", "PreDeploy.sh", "True", "Custom", false)]
    [InlineData("web.nupkg", "PreDeploy.sh", null, "Custom", false)]
    [InlineData("web.tar", "app.js", "False", "Versioned", true)]
    [InlineData("web.tar.gz", "app.js", "False", "Versioned", true)]
    public async Task TheAgent_IsAskedOnlyWhenItCouldRunSomething(string archive, string entry, string says, string mode, bool asked)
    {
        foreach (var target in new[] { "listening", "polling", "listening on Windows" })
        {
            List<(string, string)> properties = [(SpecialVariables.Action.InstallationDirectoryMode, mode), (SpecialVariables.Action.CustomInstallationDirectory, target.EndsWith("Windows") ? "C:\\web" : "/srv/web")];

            if (says != null) properties.Add((RunPackageScripts, says));

            var sent = await SendAsync(target, Archive(archive, entry), properties.ToArray());
            var template = UtilService.GetEmbeddedScriptContent(target.EndsWith("Windows") ? "DeployPackageByCalamari.ps1" : "DeployPackageByCalamari.sh");

            sent.Script.ShouldEndWith(template);
            sent.Script.Contains("deploy-package --help").ShouldBe(asked);
            if (!asked) sent.Script.ShouldBe(template);
            sent.Request.Variables.Where(v => v.Name == RunPackageScripts).Select(v => v.Value).ShouldBe(says == "False" ? ["False"] : []);
        }
    }

    // The script as the agent runs it, by the machine's own bash, and by PowerShell where there is one (GitHub's Linux machines have it), with a squid-calamari that only writes down what it was asked.
    [Theory]
    [InlineData("listening", "echo 'usage: deploy-package'", false)]
    [InlineData("listening on Windows", "echo 'usage: deploy-package'", false)]
    [InlineData("listening", "true", false)]
    [InlineData("listening on Windows", "true", false)]
    [InlineData("listening", "exit 3", false)]
    [InlineData("listening on Windows", "exit 3", false)]
    [InlineData("listening", "echo 'Unknown option --help' >&2; exit 1", false)]
    [InlineData("listening on Windows", "echo 'Unknown option --help' >&2; exit 1", false)]
    [InlineData("listening", "echo Squid.Action.Package.RunPackageScript", false)]
    [InlineData("listening on Windows", "echo Squid.Action.Package.RunPackageScript", false)]
    [InlineData("listening", "echo 'run conventions (not with Squid.Action.Package.RunPackageScripts=False).'", true)]
    [InlineData("listening on Windows", "echo 'run conventions (not with Squid.Action.Package.RunPackageScripts=False).'", true)]
    [InlineData("listening", "echo 'not with Squid.Action.Package.RunPackageScripts=False'; exit 1", true)]
    [InlineData("listening on Windows", "echo 'not with Squid.Action.Package.RunPackageScripts=False'; exit 1", true)]
    public async Task AnAgentThatCannotLeaveThemOut_StopsBeforeUnpacking(string target, string help, bool deploys)
    {
        var shell = target.EndsWith("Windows") ? "pwsh" : "bash";

        if (OperatingSystem.IsWindows() || !IsInstalled(shell)) return;

        var sent = await SendAsync(target, Archive("web.nupkg", "PreDeploy.sh"), (RunPackageScripts, "False"));
        var (exitCode, output, errors) = RunWithCalamari(shell, sent.Script, help);
        var calls = await File.ReadAllLinesAsync(Path.Combine(_folder, "calls.txt"));

        exitCode.ShouldBe(deploys ? 0 : 1, output + errors);
        calls.Length.ShouldBe(deploys ? 2 : 1);
        calls[0].ShouldBe("deploy-package --help");
        PublishOutcomeMessages.Read(new ServiceMessageParser(), output.Split('\n'))?.FailureCode.ShouldBe(PublishFailureCodes.AgentTooOld);
        output.Contains("publishFailure").ShouldBe(!deploys);
        errors.Contains("Nothing was unpacked. Update the agent").ShouldBe(!deploys);
    }

    // The name goes through three programs; squid-calamari's own tests hold it to the same text, in its help too.
    [Fact]
    public void TheNameOnTheWire_IsTheSameEverywhere()
    {
        RunPackageScripts.ShouldBe("Squid.Action.Package.RunPackageScripts");
        UtilService.GetEmbeddedScriptContent("AskCalamariToLeavePackageScriptsOut.sh").ShouldContain($"!= *\"{RunPackageScripts}\"*");
        UtilService.GetEmbeddedScriptContent("AskCalamariToLeavePackageScriptsOut.ps1").ShouldContain($".Contains('{RunPackageScripts}')");
    }

    private static bool IsInstalled(string program) => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Any(folder => File.Exists(Path.Combine(folder, program)));

    private (int ExitCode, string Output, string Errors) RunWithCalamari(string shell, string script, string help)
    {
        var calamari = Path.Combine(_folder, "squid-calamari");
        var path = Path.Combine(_folder, shell == "bash" ? "deploy.sh" : "deploy.ps1");

        File.WriteAllText(calamari, $"#!/usr/bin/env bash\necho \"$*\" >> '{_folder}/calls.txt'\nif [ \"$2\" = --help ]; then\n{help}\nfi\n");
        File.SetUnixFileMode(calamari, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        File.WriteAllText(path, script);

        var start = new ProcessStartInfo(shell, [path]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["PATH"] = $"{_folder}:{Environment.GetEnvironmentVariable("PATH")}";

        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output, errors.Result);
    }

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private async Task<(ScriptExecutionRequest Request, string Script)> SendAsync(string target, string archive, params (string Name, string Value)[] properties)
    {
        var os = target.EndsWith("Windows") ? "Windows" : "Linux";
        var intent = await IntentAsync(properties);
        var request = await RendererOf(target).RenderAsync(intent, Context(archive, os), CancellationToken.None);

        if (target == "ssh") return (request, request.ScriptBody);

        return (request, new CalamariPayloadBuilder(Mock.Of<IYamlNuGetPacker>(MockBehavior.Strict)).Build(request, request.Syntax).TemplateBody);
    }

    private static IIntentRenderer RendererOf(string target) => target switch
    {
        "ssh" => new SshIntentRenderer(),
        "polling" => new TentaclePollingIntentRenderer(),
        _ => new TentacleListeningIntentRenderer()
    };

    private static Task<ExecutionIntent> IntentAsync((string Name, string Value)[] properties)
    {
        (string Name, string Value)[] all = [(SpecialVariables.Action.PackageFeedId, "3"), (SpecialVariables.Action.PackageId, "web"), .. properties];

        var context = new ActionExecutionContext
        {
            Step = new DeploymentStepDto { Name = "Install" },
            Action = new DeploymentActionDto { Name = "Install", ActionType = SpecialVariables.ActionTypes.TentaclePackage, Properties = all.Select(p => new DeploymentActionPropertyDto { PropertyName = p.Name, PropertyValue = p.Value }).ToList() },
            Variables = [new VariableDto { Name = "Squid.Environment.Name", Value = "Production" }, new VariableDto { Name = "Squid.Project.Name", Value = "Web" }],
            SelectedPackages = [new SelectedPackageDto { ActionName = "Install", PackageReferenceName = "web", Version = "1.0.0" }]
        };

        return ((IActionHandler)new DeployPackageActionHandler()).DescribeIntentAsync(context, CancellationToken.None);
    }

    private static IntentRenderContext Context(string archive, string os) => new()
    {
        Target = new DeploymentTargetContext { Machine = new Machine { Id = 1, Name = "target" }, EndpointContext = new EndpointContext() },
        Step = new DeploymentStepDto { Name = "Install" },
        EffectiveVariables = [new VariableDto { Name = "Squid.Tentacle.OS", Value = os }],
        VariableDictionary = VariableDictionaryFactory.Create([]),
        ServerTaskId = 7,
        ReleaseVersion = "1.0.0",
        PackageReferences = [new PackageAcquisitionResult(archive, "web", "1.0.0", 10, "ab")]
    };

    private string Archive(string fileName, params string[] entries)
    {
        var path = Path.Combine(_folder, fileName);

        File.Delete(path);

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        foreach (var entry in entries) zip.CreateEntry(entry);

        return path;
    }
}
