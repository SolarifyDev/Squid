using System;
using System.Linq;
using System.Reflection;
using Autofac;
using Microsoft.Extensions.Configuration;
using Squid.Core;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Message.Models.Deployments.Execution;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// Seam tests: the guard is proven where it is used, not alone. A script goes strategy -> real runner -> real process, and the runner the container builds
/// takes its allow list from configuration. Delete the policy call from the runner, or its setting from the container, and these go red.
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class ServerScriptIsolationWiringTests : IDisposable
{
    private const string Planted = "planted-server-secret-77c1";

    private readonly List<string> _set = new();

    private void Plant(string name, string value)
    {
        System.Environment.SetEnvironmentVariable(name, value);
        _set.Add(name);
    }

    public void Dispose()
    {
        foreach (var name in _set) System.Environment.SetEnvironmentVariable(name, null);
    }

    private static IContainer BuildContainer(Dictionary<string, string> config)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(config).Build();
        var builder = new ContainerBuilder();
        var module = new SquidModule(Serilog.Core.Logger.None, configuration);
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;

        typeof(SquidModule).GetMethod("RegisterSettings", flags)!.Invoke(module, new object[] { builder });
        typeof(SquidModule).GetMethod("RegisterDependency", flags)!.Invoke(module, new object[] { builder });
        builder.RegisterInstance<IConfiguration>(configuration);

        return builder.Build();
    }

    private static async Task<List<string>> RunUserScriptAsync(ILocalProcessRunner runner, string script = "env", DeploymentFileCollection files = null)
    {
        var strategy = new LocalProcessExecutionStrategy(Mock.Of<ICalamariPayloadBuilder>(), runner);

        var request = new ScriptExecutionRequest
        {
            Machine = new Machine { Name = "local" },
            ScriptBody = script,
            DeploymentFiles = files,
            ExecutionMode = ExecutionMode.DirectScript,
            Syntax = ScriptSyntax.Bash,
            ReleaseVersion = "1.0.0",
            Variables = new List<Message.Models.Deployments.Variable.VariableDto>()
        };

        var result = await strategy.ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeTrue();

        return result.LogLines;
    }

    [Fact]
    public async Task APrivateFile_IsTheScriptAccountsAlone_AndTheScriptReadsIt()
    {
        if (OperatingSystem.IsWindows()) return;

        using var container = BuildContainer(new Dictionary<string, string>());

        var secret = DeploymentFile.Asset("private.txt", "line one"u8.ToArray()) with { IsPrivate = true };
        var plain = DeploymentFile.Asset("plain.txt", "x"u8.ToArray());

        var lines = await RunUserScriptAsync(container.Resolve<ILocalProcessRunner>(), "cat private.txt; echo; ls -l private.txt plain.txt | cut -c1-10", new DeploymentFileCollection([secret, plain]));

        lines.ShouldContain("line one");
        lines.ShouldContain("-rw-------");
        lines.Count(l => l.StartsWith("-rw-", StringComparison.Ordinal)).ShouldBe(2, "the other file is written as before");
    }

    [Fact]
    public async Task UserScript_ThroughTheStrategyAndTheContainersRunner_CannotReadServerSecrets()
    {
        Plant("Security__VariableEncryption__MasterKey", Planted);
        Plant("ConnectionStrings__Default", Planted);
        Plant("SelfCert__Password", Planted);

        using var container = BuildContainer(new Dictionary<string, string>());
        using var scope = container.BeginLifetimeScope();

        var lines = await RunUserScriptAsync(scope.Resolve<ILocalProcessRunner>());

        lines.ShouldNotContain(l => l.Contains(Planted));
        lines.ShouldContain(l => l.StartsWith("PATH=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ContainersRunner_TakesTheOperatorDenyListFromConfiguration()
    {
        Plant("MY_TOOL_HOME", "/opt/mytool");

        using var container = BuildContainer(new Dictionary<string, string> { ["ScriptEnvironment:AdditionalDeniedNames:0"] = "MY_TOOL_HOME" });
        using var scope = container.BeginLifetimeScope();

        var lines = await RunUserScriptAsync(scope.Resolve<ILocalProcessRunner>());

        lines.ShouldNotContain("MY_TOOL_HOME=/opt/mytool");
    }

    [Fact]
    public async Task ContainersRunner_WithoutConfiguration_PassesAnOperatorVariable()
    {
        Plant("MY_TOOL_HOME", "/opt/mytool");

        using var container = BuildContainer(new Dictionary<string, string>());
        using var scope = container.BeginLifetimeScope();

        var lines = await RunUserScriptAsync(scope.Resolve<ILocalProcessRunner>());

        lines.ShouldContain("MY_TOOL_HOME=/opt/mytool");
    }

    [Fact]
    public void StartupLog_IsRegistered_ToRunAtStartup()
    {
        var builder = new ContainerBuilder();

        typeof(SquidModule).GetMethod("RegisterDataSeeders", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { builder });
        builder.RegisterInstance(new Squid.Core.Settings.Scripts.ScriptEnvironmentSetting());

        using var container = builder.Build(Autofac.Builder.ContainerBuildOptions.IgnoreStartableComponents);

        var registration = container.ComponentRegistry.Registrations.Single(r => r.Activator.LimitType == typeof(ScriptEnvironmentStartupLog));

        registration.Services.OfType<Autofac.Core.TypedService>().Select(s => s.ServiceType).ShouldContain(typeof(IStartable));
    }

    [Fact]
    public void RunnerIsolationStartup_IsRegistered_ToRunAtStartup()
    {
        var builder = new ContainerBuilder();

        typeof(SquidModule).GetMethod("RegisterDataSeeders", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new object[] { builder });
        builder.RegisterInstance(new Squid.Core.Settings.Scripts.ScriptEnvironmentSetting());

        using var container = builder.Build(Autofac.Builder.ContainerBuildOptions.IgnoreStartableComponents);

        var registration = container.ComponentRegistry.Registrations.Single(r => r.Activator.LimitType == typeof(ScriptRunnerIsolationStartup));

        registration.Services.OfType<Autofac.Core.TypedService>().Select(s => s.ServiceType).ShouldContain(typeof(IStartable));
    }

    [Fact]
    public void StartupLog_ReportsDroppedNames_NeverValues()
    {
        var inherited = new List<KeyValuePair<string, string>> { new("PATH", "/bin"), new("Security__X", Planted), new("OPERATOR_VAR", Planted) };

        var dropped = new ScriptEnvironmentStartupLog().Report(inherited);

        dropped.ShouldBe(new List<string> { "Security__X" });
    }

    [Fact]
    public void StartupLog_StaysQuiet_WhenNothingIsDropped()
    {
        new ScriptEnvironmentStartupLog().Report(new List<KeyValuePair<string, string>> { new("PATH", "/bin") }).ShouldBeEmpty();
    }
}
