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
using Squid.Core.Services.DeploymentExecution.Ssh.Rendering;
using Squid.Core.Services.DeploymentExecution.Tentacle.Rendering;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Deployments.Release;

namespace Squid.UnitTests.Services.DeploymentExecution.Packages;

/// <summary>What is sent to a target for a "Deploy a Package" step, from the step's own properties through the real handler, renderers and payload builder.</summary>
public sealed class PackageScriptsDispatchTests : IDisposable
{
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

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);

        foreach (var entry in entries) zip.CreateEntry(entry);

        return path;
    }
}
