using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Checkpoints;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.UnitTests.Services.Deployments.Execution.Handlers;

namespace Squid.UnitTests.Services.Deployments.Execution;

public class ExecuteStepsPhasePackageReferencesTests : IDisposable
{
    private readonly Mock<IDeploymentLifecycle> _lifecycleMock;
    private readonly Mock<IExternalFeedDataProvider> _feedProviderMock;
    private readonly Mock<IPackageAcquisitionService> _acquisitionMock;
    private readonly Mock<IActionHandlerRegistry> _handlerRegistryMock;
    private readonly Mock<IDeploymentInterruptionService> _interruptionMock;
    private readonly Mock<IDeploymentCheckpointService> _checkpointMock;
    private readonly Mock<IServerTaskService> _taskServiceMock;
    private readonly Mock<ITransportRegistry> _transportRegistryMock;
    private readonly Mock<IExecutionStrategy> _strategyMock;
    private readonly Mock<IDeploymentTransport> _transportMock;
    private readonly Mock<IActionHandler> _actionHandlerMock;
    private readonly ExecuteStepsPhase _phase;
    private readonly DeploymentTaskContext _ctx;
    private readonly List<ScriptExecutionRequest> _capturedRequests;

    public ExecuteStepsPhasePackageReferencesTests()
    {
        _capturedRequests = new List<ScriptExecutionRequest>();
        _lifecycleMock = new Mock<IDeploymentLifecycle>();
        _feedProviderMock = new Mock<IExternalFeedDataProvider>();
        _acquisitionMock = new Mock<IPackageAcquisitionService>();
        _handlerRegistryMock = new Mock<IActionHandlerRegistry>();
        _interruptionMock = new Mock<IDeploymentInterruptionService>();
        _checkpointMock = new Mock<IDeploymentCheckpointService>();
        _taskServiceMock = new Mock<IServerTaskService>();
        _transportRegistryMock = new Mock<ITransportRegistry>();
        _strategyMock = new Mock<IExecutionStrategy>();
        _transportMock = new Mock<IDeploymentTransport>();
        _actionHandlerMock = new Mock<IActionHandler>();

        _lifecycleMock.Setup(l => l.EmitAsync(It.IsAny<DeploymentLifecycleEvent>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        _strategyMock.Setup(s => s.ExecuteScriptAsync(It.IsAny<ScriptExecutionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ScriptExecutionRequest, CancellationToken>((req, _) => _capturedRequests.Add(req))
            .ReturnsAsync(new ScriptExecutionResult { Success = true, ExitCode = 0, LogLines = new List<string>() });

        _transportMock.Setup(t => t.Strategy).Returns(_strategyMock.Object);
        _transportRegistryMock.Setup(r => r.Resolve(It.IsAny<CommunicationStyle>())).Returns(_transportMock.Object);

        _phase = new ExecuteStepsPhase(
            _handlerRegistryMock.Object,
            _lifecycleMock.Object,
            _interruptionMock.Object,
            _checkpointMock.Object,
            _taskServiceMock.Object,
            _transportRegistryMock.Object,
            _feedProviderMock.Object,
            _acquisitionMock.Object,
            new Squid.Core.Services.DeploymentExecution.Script.ServiceMessages.ServiceMessageParser(), Squid.UnitTests.Services.Deployments.Execution.Rendering.TestIntentRendererRegistry.Create(), new Mock<Squid.Core.Services.Security.IVariableEncryptionService>().Object);

        _ctx = new DeploymentTaskContext
        {
            ServerTaskId = 1,
            Deployment = new Deployment { Id = 1, EnvironmentId = 1, ChannelId = 1 },
            SelectedPackages = new List<ReleaseSelectedPackage>(),
            Steps = new List<DeploymentStepDto>(),
            Variables = new List<VariableDto>(),
            AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>(),
            AllTargetsContext = new List<DeploymentTargetContext>()
        };
    }

    public void Dispose() { }

    private DeploymentStepDto MakeStep(string actionName, string actionType = "Squid.Script") => new()
    {
        Id = 1,
        StepOrder = 1,
        Name = "Deploy Package",
        StepType = "DeployPackage",
        Condition = "Success",
        StartTrigger = "StartAfterPrevious",
        PackageRequirement = "AfterPackageAcquisition",
        Actions = new List<DeploymentActionDto>
        {
            new()
            {
                Id = 1,
                ActionOrder = 1,
                Name = actionName,
                ActionType = actionType,
                IsDisabled = false,
                Properties = new List<DeploymentActionPropertyDto>
                {
                    new() { PropertyName = "Squid.Action.Script.ScriptBody", PropertyValue = "echo 'test'" },
                    new() { PropertyName = "Squid.Action.Script.Syntax", PropertyValue = "Bash" }
                }
            }
        }
    };

    private DeploymentTargetContext MakeTargetContext() => new()
    {
        Machine = new Machine { Id = 1, Name = "target-1", Roles = "web" },
        CommunicationStyle = CommunicationStyle.Ssh,
        Transport = _transportMock.Object,
        EndpointContext = new EndpointContext()
    };

    private void SetupActionHandler(string actionName)
    {
        _handlerRegistryMock.Setup(r => r.ResolveScope(It.IsAny<DeploymentActionDto>())).Returns(ExecutionScope.TargetLevel);
        _handlerRegistryMock.Setup(r => r.Resolve(It.IsAny<DeploymentActionDto>())).Returns(_actionHandlerMock.Object);

        _actionHandlerMock.SetupDescribeIntentAsRunScript(scriptBody: "echo 'test'");
    }

    [Fact]
    public async Task BuildPackageReferences_PackageAcquiredForAction_PopulatesPackageReferences()
    {
        const string actionName = "Deploy Web";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "nginx", Version = "1.21.0" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["nginx"] = new PackageAcquisitionResult("/tmp/nginx.1.21.0.nupkg", "nginx", "1.21.0", 5000, "abc123")
        };
        _ctx.Steps = new List<DeploymentStepDto> { MakeStep(actionName) };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(1);
        var request = _capturedRequests[0];
        request.PackageReferences.Count.ShouldBe(1);
        request.PackageReferences[0].PackageId.ShouldBe("nginx");
        request.PackageReferences[0].Version.ShouldBe("1.21.0");
        request.PackageReferences[0].LocalPath.ShouldBe("/tmp/nginx.1.21.0.nupkg");
        request.PackageReferences[0].SizeBytes.ShouldBe(5000);
        request.PackageReferences[0].Hash.ShouldBe("abc123");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResumeGitScript_OnlyFetchesAndLogsACommitWhenFreshDispatchIsNeeded(bool reattached)
    {
        const string url = "https://example.com/repo.git";
        var step = MakeStep("Run Git script");
        step.IsRequired = true;
        step.Actions[0].Properties.AddRange([
            new() { PropertyName = SpecialVariables.Action.ScriptSource, PropertyValue = SpecialVariables.ScriptSources.GitRepository },
            new() { PropertyName = SpecialVariables.Action.GitRepositoryUrl, PropertyValue = url },
            new() { PropertyName = SpecialVariables.Action.ScriptPath, PropertyValue = "deploy.sh" }
        ]);
        _ctx.Steps = [step];
        _ctx.IsResume = true;
        _ctx.AllTargetsContext = [MakeTargetContext()];
        var reader = new Mock<IGitScriptSourceReader>(MockBehavior.Strict);
        var commit = new string('b', 40);
        if (!reattached)
            reader.Setup(r => r.ReadAsync(url, "main", "deploy.sh", It.IsAny<CancellationToken>())).ReturnsAsync(new GitScript("echo fresh", commit));
        _handlerRegistryMock.Setup(r => r.ResolveScope(It.IsAny<DeploymentActionDto>())).Returns(ExecutionScope.TargetLevel);
        _handlerRegistryMock.Setup(r => r.Resolve(It.IsAny<DeploymentActionDto>())).Returns(new RunScriptActionHandler(reader.Object));
        _strategyMock.Setup(s => s.TryReattachScriptAsync(It.IsAny<ScriptExecutionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(reattached ? new ScriptExecutionResult { Success = true, LogLines = [] } : null);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _strategyMock.Verify(s => s.TryReattachScriptAsync(It.Is<ScriptExecutionRequest>(r => r.ServerTaskId == 1 && r.StepId == 1 && r.ActionId == 1 && r.Machine.Id == 1 && r.ScriptBody == null), It.IsAny<CancellationToken>()), Times.Once);
        _capturedRequests.Count.ShouldBe(reattached ? 0 : 1);
        if (reattached) reader.VerifyNoOtherCalls();
        _lifecycleMock.Verify(l => l.EmitAsync(It.Is<ScriptProgressReceivedEvent>(e => e.Context.ScriptOutputChunk.Any(line => line.Text.Contains(commit))), It.IsAny<CancellationToken>()), reattached ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task PackageRunScript_UsesTheSameReleaseSelectionForTheBodyAndSshAttachment()
    {
        const string actionName = "Run deployment script";
        var selected = new ReleaseSelectedPackage { ActionName = actionName, PackageReferenceName = "scripts", FeedId = 10, Version = "1.0" };
        var other = new ReleaseSelectedPackage { ActionName = actionName, PackageReferenceName = "scripts", FeedId = 11, Version = "2.0" };
        var expected = new PackageAcquisitionResult("/tmp/scripts.1.0.zip", "scripts", "1.0", 100, "hash1");
        var unexpected = new PackageAcquisitionResult("/tmp/scripts.2.0.zip", "scripts", "2.0", 200, "hash2");
        _ctx.SelectedPackages = [selected, other];
        _ctx.AcquiredReleasePackages[selected] = expected;
        _ctx.AcquiredReleasePackages[other] = unexpected;
        _ctx.AcquiredPackages["scripts"] = unexpected;
        var step = MakeStep(actionName);
        step.Actions[0].Properties.AddRange([
            new() { PropertyName = SpecialVariables.Action.ScriptSource, PropertyValue = SpecialVariables.ScriptSources.Package },
            new() { PropertyName = SpecialVariables.Action.PackageId, PropertyValue = "scripts" },
            new() { PropertyName = SpecialVariables.Action.PackageFeedId, PropertyValue = "10" },
            new() { PropertyName = SpecialVariables.Action.ScriptFileName, PropertyValue = "deploy.sh" }
        ]);
        _ctx.Steps = [step];
        _ctx.AllTargetsContext = [MakeTargetContext()];
        var reader = new Mock<IPackageScriptSourceReader>(MockBehavior.Strict);
        reader.Setup(r => r.Read(expected.LocalPath, "deploy.sh")).Returns("echo selected-release-script");
        var handler = new RunScriptActionHandler(new Mock<IGitScriptSourceReader>(MockBehavior.Strict).Object, reader.Object);
        _handlerRegistryMock.Setup(r => r.ResolveScope(It.IsAny<DeploymentActionDto>())).Returns(ExecutionScope.TargetLevel);
        _handlerRegistryMock.Setup(r => r.Resolve(It.IsAny<DeploymentActionDto>())).Returns(handler);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        var request = _capturedRequests.Single();
        request.ScriptBody.ShouldBe("echo selected-release-script");
        request.PackageReferences.ShouldBe([expected]);
    }

    [Fact]
    public async Task BuildPackageReferences_NoAcquiredPackages_ReturnsEmptyList()
    {
        const string actionName = "Deploy Web";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "nginx", Version = "1.21.0" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>();
        _ctx.Steps = new List<DeploymentStepDto> { MakeStep(actionName) };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(1);
        _capturedRequests[0].PackageReferences.ShouldBeEmpty();
    }

    [Fact]
    public async Task BuildPackageReferences_MultiplePackagesForSameAction_AllIncluded()
    {
        const string actionName = "Deploy Web";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "nginx", Version = "1.21.0" },
            new() { Id = 2, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "redis", Version = "7.0.0" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["nginx"] = new PackageAcquisitionResult("/tmp/nginx.1.21.0.nupkg", "nginx", "1.21.0", 5000, "abc123"),
            ["redis"] = new PackageAcquisitionResult("/tmp/redis.7.0.0.nupkg", "redis", "7.0.0", 3000, "def456")
        };
        _ctx.Steps = new List<DeploymentStepDto> { MakeStep(actionName) };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(1);
        var request = _capturedRequests[0];
        request.PackageReferences.Count.ShouldBe(2);
        request.PackageReferences.ShouldContain(p => p.PackageId == "nginx" && p.Version == "1.21.0");
        request.PackageReferences.ShouldContain(p => p.PackageId == "redis" && p.Version == "7.0.0");
    }

    [Fact]
    public async Task BuildPackageReferences_WindowsServiceAction_PreservesSelectedPackageOrder()
    {
        const string actionName = "Deploy Worker";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "Order.Worker", Version = "1.2.3" },
            new() { Id = 2, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "Order.Config", Version = "4.5.6" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["Order.Config"] = new PackageAcquisitionResult("/tmp/order-config.4.5.6.nupkg", "Order.Config", "4.5.6", 2000, "config-hash"),
            ["order.worker"] = new PackageAcquisitionResult("/tmp/order-worker.1.2.3.nupkg", "Order.Worker", "1.2.3", 5000, "worker-hash")
        };
        _ctx.Steps = new List<DeploymentStepDto>
        {
            MakeStep(actionName, actionType: SpecialVariables.ActionTypes.DeployWindowsService)
        };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(1);
        _capturedRequests[0].ActionName.ShouldBe(actionName);
        _capturedRequests[0].PackageReferences.Select(p => p.PackageId).ShouldBe(new[] { "Order.Worker", "Order.Config" });
    }

    [Fact]
    public async Task BuildPackageReferences_PackagesForDifferentActions_OnlyRelevantIncluded()
    {
        const string actionName = "Deploy Web";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "nginx", Version = "1.21.0" },
            new() { Id = 2, ReleaseId = 1, FeedId = 10, ActionName = "Deploy Database", PackageReferenceName = "postgres", Version = "15.0" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["nginx"] = new PackageAcquisitionResult("/tmp/nginx.1.21.0.nupkg", "nginx", "1.21.0", 5000, "abc123"),
            ["postgres"] = new PackageAcquisitionResult("/tmp/postgres.15.0.nupkg", "postgres", "15.0", 8000, "xyz789")
        };
        _ctx.Steps = new List<DeploymentStepDto> { MakeStep(actionName) };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(1);
        var request = _capturedRequests[0];
        request.PackageReferences.Count.ShouldBe(1);
        request.PackageReferences[0].PackageId.ShouldBe("nginx");
        request.PackageReferences.ShouldNotContain(p => p.PackageId == "postgres");
    }

    [Fact]
    public async Task BuildPackageReferences_CaseInsensitiveActionNameMatching()
    {
        const string actionName = "Deploy Web";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = "DEPLOY WEB", PackageReferenceName = "nginx", Version = "1.21.0" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["nginx"] = new PackageAcquisitionResult("/tmp/nginx.1.21.0.nupkg", "nginx", "1.21.0", 5000, "abc123")
        };
        _ctx.Steps = new List<DeploymentStepDto> { MakeStep(actionName) };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(1);
        _capturedRequests[0].PackageReferences.Count.ShouldBe(1);
        _capturedRequests[0].PackageReferences[0].PackageId.ShouldBe("nginx");
    }

    [Fact]
    public async Task BuildPackageReferences_NoSelectedPackages_ReturnsEmptyList()
    {
        const string actionName = "Deploy Web";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>();
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["nginx"] = new PackageAcquisitionResult("/tmp/nginx.1.21.0.nupkg", "nginx", "1.21.0", 5000, "abc123")
        };
        _ctx.Steps = new List<DeploymentStepDto> { MakeStep(actionName) };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(1);
        _capturedRequests[0].PackageReferences.ShouldBeEmpty();
    }

    [Fact]
    public async Task BuildPackageReferences_OneAcquiredPackageTwoActions_OnlyMatchingActionGetsPackage()
    {
        const string action1Name = "Deploy Web";
        const string action2Name = "Deploy Database";

        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = action1Name, PackageReferenceName = "nginx", Version = "1.21.0" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["nginx"] = new PackageAcquisitionResult("/tmp/nginx.1.21.0.nupkg", "nginx", "1.21.0", 5000, "abc123")
        };

        var step1 = MakeStep(action1Name);
        step1.StepOrder = 1;
        var step2 = MakeStep(action2Name);
        step2.Id = 2;
        step2.StepOrder = 2;
        step2.Actions[0].Id = 2;

        _ctx.Steps = new List<DeploymentStepDto> { step1, step2 };
        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { MakeTargetContext() };

        _handlerRegistryMock.Setup(r => r.ResolveScope(It.IsAny<DeploymentActionDto>())).Returns(ExecutionScope.TargetLevel);
        _handlerRegistryMock.Setup(r => r.Resolve(It.IsAny<DeploymentActionDto>())).Returns(_actionHandlerMock.Object);

        _actionHandlerMock.SetupDescribeIntentAsRunScript();

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(2);

        var request1 = _capturedRequests[0];
        request1.ActionName.ShouldBe(action1Name);
        request1.PackageReferences.Count.ShouldBe(1);
        request1.PackageReferences[0].PackageId.ShouldBe("nginx");

        var request2 = _capturedRequests[1];
        request2.ActionName.ShouldBe(action2Name);
        request2.PackageReferences.ShouldBeEmpty();
    }

    [Fact]
    public async Task BuildPackageReferences_MultipleTargets_EachGetsPackageReferences()
    {
        const string actionName = "Deploy Web";
        _ctx.SelectedPackages = new List<ReleaseSelectedPackage>
        {
            new() { Id = 1, ReleaseId = 1, FeedId = 10, ActionName = actionName, PackageReferenceName = "nginx", Version = "1.21.0" }
        };
        _ctx.AcquiredPackages = new Dictionary<string, PackageAcquisitionResult>
        {
            ["nginx"] = new PackageAcquisitionResult("/tmp/nginx.1.21.0.nupkg", "nginx", "1.21.0", 5000, "abc123")
        };
        _ctx.Steps = new List<DeploymentStepDto> { MakeStep(actionName) };

        var target1 = MakeTargetContext();
        target1.Machine.Name = "target-1";
        var target2 = MakeTargetContext();
        target2.Machine.Id = 2;
        target2.Machine.Name = "target-2";

        _ctx.AllTargetsContext = new List<DeploymentTargetContext> { target1, target2 };

        SetupActionHandler(actionName);

        await _phase.ExecuteAsync(_ctx, CancellationToken.None);

        _capturedRequests.Count.ShouldBe(2);
        _capturedRequests[0].PackageReferences.Count.ShouldBe(1);
        _capturedRequests[0].PackageReferences[0].PackageId.ShouldBe("nginx");
        _capturedRequests[1].PackageReferences.Count.ShouldBe(1);
        _capturedRequests[1].PackageReferences[0].PackageId.ShouldBe("nginx");
    }
}
