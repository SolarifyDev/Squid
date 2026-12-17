using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Snapshots;

namespace Squid.UnitTests.Services.Deployments.Runbooks;

public class RunbookPublicationValidatorTests
{
    [Fact]
    public void EnsureSupported_RejectsEmptyOrDisabledProcess()
    {
        var empty = new DeploymentProcessSnapshotDataDto();
        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(empty))
            .Code.ShouldBe("runbook.unsupported_draft");

        var disabled = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Disabled step",
                    IsDisabled = true,
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Script",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            Properties = new Dictionary<string, string> { [SpecialVariables.Action.ScriptBody] = "echo hi" }
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(disabled))
            .Code.ShouldBe("runbook.unsupported_draft");
    }

    [Theory]
    [InlineData(SpecialVariables.ScriptSyntax.Bash, "echo #{MyVar}")]
    [InlineData(SpecialVariables.ScriptSyntax.PowerShell, "Write-Host '#{MyVar}'")]
    [InlineData(SpecialVariables.ScriptSyntax.Python, "print('#{MyVar}')")]
    public void EnsureSupported_AllowsAnyScriptSyntaxVariablesAndStandardStepProperties(string syntax, string body)
    {
        var registry = MockRegistry(SpecialVariables.ActionTypes.Script);
        var draft = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Ops Step",
                    Condition = "Always",
                    StartTrigger = SpecialVariables.StartTriggers.StartWithPrevious,
                    IsRequired = false,
                    Properties = new Dictionary<string, string>
                    {
                        [SpecialVariables.Step.TargetRoles] = "web",
                        [SpecialVariables.Step.RunOnServer] = "true",
                        ["Squid.Step.TimeoutInMinutes"] = "15",
                        ["Squid.Step.MaxParallelism"] = "4"
                    },
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Run Script",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            Properties = new Dictionary<string, string>
                            {
                                [SpecialVariables.Action.ScriptSource] = "Inline",
                                [SpecialVariables.Action.ScriptSyntax] = syntax,
                                [SpecialVariables.Action.ScriptBody] = body
                            }
                        }
                    ]
                }
            ]
        };

        Should.NotThrow(() => RunbookPublicationValidator.EnsureSupported(draft, registry.Object));
    }

    [Fact]
    public void EnsureSupported_RejectsWorkerPoolId()
    {
        var registry = MockRegistry(SpecialVariables.ActionTypes.Script);
        var draft = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Ops Step",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Run Script",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            WorkerPoolId = 3,
                            Properties = new Dictionary<string, string>
                            {
                                [SpecialVariables.Action.ScriptSource] = "Inline",
                                [SpecialVariables.Action.ScriptBody] = "echo ok"
                            }
                        }
                    ]
                }
            ]
        };

        var ex = Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(draft, registry.Object));
        ex.Code.ShouldBe("runbook.unsupported_draft");
        ex.Message.ShouldContain("worker pool");
    }

    [Fact]
    public void EnsureSupported_AllowsAnyRegisteredNonScriptActionType()
    {
        var registry = MockRegistry(SpecialVariables.ActionTypes.KubernetesDeployRawYaml);
        var draft = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "K8s Step",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Apply YAML",
                            ActionType = SpecialVariables.ActionTypes.KubernetesDeployRawYaml
                        }
                    ]
                }
            ]
        };

        Should.NotThrow(() => RunbookPublicationValidator.EnsureSupported(draft, registry.Object));
    }

    [Fact]
    public void EnsureSupported_RejectsUnregisteredActionType()
    {
        var registry = MockRegistry(SpecialVariables.ActionTypes.Script);
        var draft = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Unknown",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Mystery Action",
                            ActionType = "Squid.DoesNotExist"
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(draft, registry.Object))
            .Message.ShouldContain("Squid.DoesNotExist");
    }

    [Fact]
    public void EnsureSupported_RejectsEmptyInlineScriptBody_AndRejectsPackageScript()
    {
        var emptyInline = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Inline",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Blank",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            Properties = new Dictionary<string, string>
                            {
                                [SpecialVariables.Action.ScriptSource] = "Inline",
                                [SpecialVariables.Action.ScriptBody] = "   "
                            }
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(emptyInline))
            .Code.ShouldBe("runbook.unsupported_draft");

        var packageScript = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Package",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "From Package",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            Properties = new Dictionary<string, string>
                            {
                                [SpecialVariables.Action.ScriptSource] = "Package"
                            }
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(packageScript))
            .Code.ShouldBe("runbook.unsupported_draft");
    }

    [Theory]
    [InlineData(SpecialVariables.ActionTypes.Manual)]
    [InlineData(SpecialVariables.ActionTypeAliases.ManualIntervention)]
    [InlineData(SpecialVariables.ActionTypes.HealthCheck)]
    [InlineData(SpecialVariables.ActionTypes.TentaclePackage)]
    [InlineData(SpecialVariables.ActionTypes.DeployToIISWebSite)]
    [InlineData(SpecialVariables.ActionTypeAliases.IIS)]
    [InlineData(SpecialVariables.ActionTypes.DeployWindowsService)]
    [InlineData(SpecialVariables.ActionTypeAliases.WindowsService)]
    [InlineData(SpecialVariables.ActionTypes.HelmChartUpgrade)]
    public void EnsureSupported_RejectsManualHealthCheckAndPackageRequiringActionTypes(string actionType)
    {
        var registry = MockRegistry(actionType);
        var draft = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Unsupported Action",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Blocked",
                            ActionType = actionType
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(draft, registry.Object))
            .Code.ShouldBe("runbook.unsupported_draft");
    }

    [Theory]
    [InlineData(SpecialVariables.ActionTypes.KubernetesDeployRawYaml, SpecialVariables.Action.PackageId, "my-manifests")]
    [InlineData(SpecialVariables.ActionTypes.KubernetesDeployRawYaml, SpecialVariables.Action.PackageFeedId, "1")]
    [InlineData(SpecialVariables.ActionTypes.KubernetesDeployContainers, "Squid.Action.KubernetesContainers.Containers", "[{\"Name\":\"web\",\"PackageId\":\"my-app\",\"FeedId\":\"1\"}]")]
    public void EnsureSupported_RejectsPackageBackedActions(string actionType, string propKey, string propVal)
    {
        var registry = MockRegistry(actionType);
        var draft = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Packaged",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "WithPackage",
                            ActionType = actionType,
                            Properties = new Dictionary<string, string> { [propKey] = propVal }
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(draft, registry.Object))
            .Code.ShouldBe("runbook.unsupported_draft");
    }

    [Fact]
    public void EnsureSupported_RejectsReleaseOnlySettings()
    {
        var withChannels = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Release-scoped",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Scoped",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            Channels = [5],
                            Properties = new Dictionary<string, string> { [SpecialVariables.Action.ScriptBody] = "echo ok" }
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(withChannels))
            .Code.ShouldBe("runbook.unsupported_draft");

        var withVersioning = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Versioning",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Versioned",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            CanBeUsedForProjectVersioning = true,
                            Properties = new Dictionary<string, string> { [SpecialVariables.Action.ScriptBody] = "echo ok" }
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(withVersioning))
            .Code.ShouldBe("runbook.unsupported_draft");
    }

    [Theory]
    [InlineData(SpecialVariables.Action.ScriptSource, "GitRepository")]
    [InlineData("Squid.Action.Script.ExecutionLocation", "WorkerPool")]
    [InlineData("Squid.Action.Script.ExecutionLocation", "WorkerPoolForRoles")]
    public void EnsureSupported_RejectsUnimplementedScriptSourceAndExecutionLocations(string propertyName, string propertyValue)
    {
        var draft = new DeploymentProcessSnapshotDataDto
        {
            StepSnapshots =
            [
                new DeploymentStepSnapshotDataDto
                {
                    Id = 1,
                    Name = "Unsupported",
                    ActionSnapshots =
                    [
                        new DeploymentActionSnapshotDataDto
                        {
                            Id = 10,
                            Name = "Script",
                            ActionType = SpecialVariables.ActionTypes.Script,
                            Properties = new Dictionary<string, string>
                            {
                                [SpecialVariables.Action.ScriptBody] = "echo ok",
                                [propertyName] = propertyValue
                            }
                        }
                    ]
                }
            ]
        };

        Should.Throw<RunbookValidationException>(() => RunbookPublicationValidator.EnsureSupported(draft))
            .Code.ShouldBe("runbook.unsupported_draft");
    }

    private static Mock<IActionHandlerRegistry> MockRegistry(params string[] supportedTypes)
    {
        var set = new HashSet<string>(supportedTypes, StringComparer.OrdinalIgnoreCase);
        var registry = new Mock<IActionHandlerRegistry>();
        registry.Setup(r => r.Resolve(It.IsAny<DeploymentActionDto>()))
            .Returns((DeploymentActionDto a) => set.Contains(a.ActionType) ? Mock.Of<IActionHandler>() : null);
        return registry;
    }
}
