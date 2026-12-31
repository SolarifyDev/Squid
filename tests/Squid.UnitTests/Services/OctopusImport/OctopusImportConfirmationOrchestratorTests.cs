using System.Linq;
using System.Text.Json;
using Mediator.Net;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.OctopusImport.Secrets;
using Squid.Core.Services.OctopusImport.History;
using Squid.Core.Services.OctopusImport.Mapping;
using Squid.Core.Services.OctopusImport.SourceMap;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Teams;
using Squid.Message.Models.Teams;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Enums;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.Deployments.Channel;
using Squid.Message.Models.Deployments.Environment;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Project;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Models.Deployments.Release;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.OctopusImport;

namespace Squid.UnitTests.Services.OctopusImport;

public partial class OctopusImportConfirmationOrchestratorTests
{
    // The session is admitted only at the version the validated plan was read with: a plan validated again meanwhile is never imported.
    [Fact]
    public async Task ConfirmAsync_StartsAtTheVersionThePlanWasReadWith()
    {
        var harness = CreateRichHarness();

        await harness.Sut.ConfirmAsync(harness.Request with { ValidatedDataVersion = [9, 8, 7] }, CancellationToken.None);

        harness.SessionService.ExpectedDataVersion.ShouldBe([9, 8, 7]);
    }

    [Fact]
    public async Task ConfirmAsync_SucceedsAndCapturesCreatedAndReusedOutcomes()
    {
        var harness = CreateRichHarness();

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        result.Result.Succeeded.ShouldBeTrue();
        harness.SessionService.CurrentSession.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.SessionService.TryStartConfirmationCalls.ShouldBe(1);
        harness.SessionService.RecordResultCalls.ShouldBe(1);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(1);

        var recorded = harness.SessionService.RecordedResult;
        recorded.ShouldNotBeNull();
        recorded.Succeeded.ShouldBeTrue();
        recorded.Diagnostics.ShouldBeEmpty();

        recorded.Resources.Count.ShouldBe(13);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.ProjectGroup.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.Environment.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Reused);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.Lifecycle.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.LifecyclePhase.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.Project.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.Channel.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.VariableSet.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.VariableOne.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.VariableTwo.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.DeploymentProcess.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.DeploymentStep.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.DeploymentAction.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.Release.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);

        recorded.IdMappings.Count.ShouldBe(13);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.Environment.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Reused);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.ProjectGroup.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.Project.SourceId).DestinationId.ShouldBe(1001);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.VariableSet.SourceId).DestinationId.ShouldBe(1002);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.VariableOne.SourceId).DestinationId.ShouldBe(1004);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.VariableTwo.SourceId).DestinationId.ShouldBe(1005);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.DeploymentProcess.SourceId).DestinationId.ShouldBe(1003);
        recorded.IdMappings.Single(m => m.SourceId == harness.Nodes.Release.SourceId).DestinationId.ShouldBe(1009);
        harness.ProcessMapper.Invocations
            .Select(invocation => invocation.Arguments[1])
            .OfType<OctopusImportIdMap>()
            .Single()
            .TryGetDestinationId(harness.Nodes.DeploymentProcess.SourceId, OctopusResourceKind.DeploymentProcess.ToString(), out var mappedProcessId)
            .ShouldBeTrue();
        mappedProcessId.ShouldBe(1003);

        harness.Nodes.ChannelUpdate.Captured.ShouldNotBeNull();
        harness.Nodes.ChannelUpdate.Captured.ProjectId.ShouldBe(1001);
        harness.Nodes.ChannelUpdate.Captured.LifecycleId.ShouldBe(13);
        harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0])
            .OfType<CreateProjectGroupCommand>()
            .Single()
            .ProjectGroup.Description.ShouldBeEmpty();

        var releaseCommand = harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0])
            .OfType<CreateReleaseCommand>()
            .Single();
        releaseCommand.SpaceId.ShouldBe(harness.Nodes.DestinationSpaceId);
        releaseCommand.ProjectId.ShouldBe(1001);
        releaseCommand.ChannelId.ShouldBe(1008);
        releaseCommand.Version.ShouldBe("1.0.0");
        releaseCommand.ReleaseNote.ShouldBe("Imported release notes");
        releaseCommand.SelectedPackages.Single().ActionName.ShouldBe("Run");
        releaseCommand.SelectedPackages.Single().PackageReferenceName.ShouldBe("app");
        releaseCommand.SelectedPackages.Single().Version.ShouldBe("1.2.3");
        releaseCommand.SelectedPackages.Single().FeedId.ShouldBe(77);
        releaseCommand.HistoricalCreatedDate.ShouldBe(
            harness.Nodes.Release.GetSource<OctopusReleaseDto>().Assembled);

        harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0])
            .OfType<UpdateVariableSetCommand>()
            .Single()
            .Name.ShouldBe(harness.Nodes.Project.Name);
    }

    [Fact]
    public async Task ConfirmAsync_UsesExistingMediatorCommandsInDependencyOrder()
    {
        var harness = CreateRichHarness();

        await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        var commandNames = harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0].GetType().Name)
            .ToList();

        commandNames.ShouldBe(
        [
            nameof(CreateProjectGroupCommand),
            nameof(CreateLifeCycleCommand),
            nameof(CreateProjectCommand),
            nameof(UpdateVariableSetCommand),
            nameof(CreateDeploymentStepCommand),
            nameof(CreateReleaseCommand)
        ]);
    }

    [Fact]
    public async Task ConfirmAsync_WhenProjectHasMultipleChannels_ReusesDefaultAndCreatesTheOthers()
    {
        var harness = CreateRichHarness();
        var nonDefaultChannel = Node(
            "Channels-2",
            OctopusResourceKind.Channel,
            OctopusDocumentKind.Channel,
            "Beta",
            new OctopusChannelDto
            {
                Id = "Channels-2",
                Name = "Beta",
                Slug = "beta",
                ProjectId = harness.Nodes.Project.SourceId,
                LifecycleId = harness.Nodes.Lifecycle.SourceId,
                IsDefault = false
            },
            harness.Nodes.Project.SourceId);
        var resources = harness.DependencyPlan.OrderedResources.ToList();
        resources.Insert(resources.FindIndex(r => r.SourceId == harness.Nodes.Channel.SourceId) + 1, nonDefaultChannel);
        var dependencyPlan = BuildDependencyPlan(resources);
        var previewPlan = BuildPreviewPlan(resources, reusedResources: [harness.Nodes.Environment]);
        harness.Mediator
            .Setup(m => m.SendAsync<CreateChannelCommand, CreateChannelResponse>(It.IsAny<CreateChannelCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateChannelResponse
            {
                Data = new ChannelDto
                {
                    Id = 1010,
                    Name = "Beta",
                    Slug = "beta",
                    ProjectId = 1001,
                    LifecycleId = 13,
                    SpaceId = harness.Nodes.DestinationSpaceId,
                    IsDefault = false
                }
            });
        var request = harness.Request with
        {
            Graph = new OctopusResourceGraph(resources, [], [], []),
            DependencyPlan = dependencyPlan,
            PreviewPlan = previewPlan
        };

        var result = await harness.Sut.ConfirmAsync(request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.ChannelDataProvider.Verify(
            p => p.UpdateChannelAsync(It.IsAny<Channel>(), false, It.IsAny<CancellationToken>()),
            Times.Once);
        var command = harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0])
            .OfType<CreateChannelCommand>()
            .Single();
        command.Channel.Name.ShouldBe("Beta");
        command.Channel.ProjectId.ShouldBe(1001);
        command.Channel.LifecycleId.ShouldBe(13);
        command.Channel.IsDefault.ShouldBeFalse();
        result.Result.IdMappings.Single(m => m.SourceId == nonDefaultChannel.SourceId).DestinationId.ShouldBe(1010);
    }

    [Fact]
    public async Task ConfirmAsync_ResolvesReleasePackageFeedFromItsProcessSnapshot()
    {
        var harness = CreateRichHarness();
        var release = harness.Nodes.Release.GetSource<OctopusReleaseDto>();
        release.ProjectDeploymentProcessSnapshotId = "DeploymentProcesses-1-Snapshot";
        var snapshot = new OctopusResourceNode(
            release.ProjectDeploymentProcessSnapshotId,
            "Historical process",
            OctopusResourceKind.DeploymentProcessSnapshot,
            OctopusDocumentKind.DeploymentProcessSnapshot,
            "snapshot.json",
            release.ProjectId,
            null,
            true,
            new OctopusDeploymentProcessDto
            {
                Id = release.ProjectDeploymentProcessSnapshotId,
                OwnerId = release.ProjectId,
                Steps =
                [
                    new OctopusDeploymentStepDto
                    {
                        Actions =
                        [
                            new OctopusDeploymentActionDto
                            {
                                Name = "Run",
                                Packages =
                                [
                                    new OctopusActionPackageDto
                                    {
                                        Name = "app",
                                        FeedId = "88"
                                    }
                                ]
                            }
                        ]
                    }
                ]
            });
        var request = harness.Request with
        {
            Graph = new OctopusResourceGraph(
                harness.Request.Graph.Resources.Concat([snapshot]).ToList(),
                [],
                [],
                [])
        };

        var result = await harness.Sut.ConfirmAsync(request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        var releaseCommand = harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0])
            .OfType<CreateReleaseCommand>()
            .Single();
        releaseCommand.SelectedPackages.Single().FeedId.ShouldBe(88);
    }

    [Fact]
    public async Task ConfirmAsync_DoesNotResolveReleasePackageFeedFromAnotherProjectAction()
    {
        var harness = CreateRichHarness();
        var foreignAction = new OctopusResourceNode(
            "Actions-Foreign",
            "Run",
            OctopusResourceKind.DeploymentAction,
            OctopusDocumentKind.DeploymentProcess,
            "foreign-process.json",
            "Projects-2",
            "Steps-Foreign",
            false,
            new OctopusDeploymentActionDto
            {
                Id = "Actions-Foreign",
                Name = "Run",
                Packages =
                [
                    new OctopusActionPackageDto
                    {
                        Name = "app",
                        FeedId = "Feeds-Missing"
                    }
                ]
            });
        var orderedResources = new[] { foreignAction }
            .Concat(harness.DependencyPlan.OrderedResources)
            .ToList();
        var dependencyPlan = new OctopusImportDependencyPlan(orderedResources, [], [], []);
        var previewPlan = BuildPreviewPlan(orderedResources, reusedResources: [harness.Nodes.Environment]);
        previewPlan.Resources.Single(resource => resource.SourceId == foreignAction.SourceId).PreviewAction = OctopusImportPreviewAction.Skip;
        previewPlan.Resources.Single(resource => resource.SourceId == foreignAction.SourceId).OutcomeState = OctopusImportResourceOutcomeState.Skipped;
        var request = harness.Request with
        {
            DependencyPlan = dependencyPlan,
            PreviewPlan = previewPlan,
            Graph = new OctopusResourceGraph(orderedResources, [], [], [])
        };

        var result = await harness.Sut.ConfirmAsync(request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        var releaseCommand = harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0])
            .OfType<CreateReleaseCommand>()
            .Single();
        releaseCommand.SelectedPackages.Single().FeedId.ShouldBe(77);
    }

    [Fact]
    public async Task ConfirmAsync_PrimaryReleasePackageWithEmptyReferenceName_ResolvesPackageIdAndFallsBackToActionName()
    {
        var harness = CreateRichHarness();
        var actionPackage = harness.Nodes.DeploymentAction.GetSource<OctopusDeploymentActionDto>().Packages.Single();
        actionPackage.Name = string.Empty;
        actionPackage.PackageId = "DaozeskIM.WebApi";
        var releaseDto = harness.Nodes.Release.GetSource<OctopusReleaseDto>();
        releaseDto.SelectedPackages =
        [
            new OctopusSelectedPackageDto { ActionName = "Run", PackageReferenceName = string.Empty, Version = "1.2.3" },
            new OctopusSelectedPackageDto
            {
                ActionName = "DeletedHistoricalStep",
                PackageReferenceName = string.Empty,
                Version = "1.0.0",
                ExtensionData = new Dictionary<string, JsonElement>
                {
                    ["FeedId"] = JsonSerializer.SerializeToElement(actionPackage.FeedId)
                }
            }
        ];

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        var releaseCommand = harness.Mediator.Invocations
            .Where(invocation => invocation.Method.Name == nameof(IMediator.SendAsync))
            .Select(invocation => invocation.Arguments[0])
            .OfType<CreateReleaseCommand>()
            .Single();
        releaseCommand.SelectedPackages.Select(p => (p.ActionName, p.PackageReferenceName, p.FeedId, p.Version)).ShouldBe(
        [
            ("Run", "DaozeskIM.WebApi", 77, "1.2.3"),
            ("DeletedHistoricalStep", "DeletedHistoricalStep", 77, "1.0.0")
        ]);
        var fallbackWarnings = result.Result.Resources
            .Single(r => r.SourceId == harness.Nodes.Release.SourceId)
            .Diagnostics
            .Where(d => d.Code == OctopusImportConfirmationDiagnosticCodes.ReleasePackageReferenceNameFallback)
            .ToList();
        var warning = fallbackWarnings.ShouldHaveSingleItem();
        warning.Severity.ShouldBe(OctopusImportCompatibilitySeverity.Warning);
        warning.Message.ShouldContain("1.0.0");
        warning.Message.ShouldContain("DeletedHistoricalStep");
    }

    [Fact]
    public async Task ConfirmAsync_WhenReleasePackageFeedCannotBeResolved_BlocksBeforeTransaction()
    {
        var harness = CreateRichHarness();
        var previewValidator = new OctopusImportPreviewValidator();
        harness.PreviewValidator
            .Setup(v => v.Validate(
                It.IsAny<OctopusResourceGraph>(),
                It.IsAny<OctopusImportDependencyPlan>(),
                It.IsAny<OctopusImportConflictDiscoveryResult>(),
                It.IsAny<OctopusImportPreviewPlanDto>()))
            .Returns<OctopusResourceGraph, OctopusImportDependencyPlan, OctopusImportConflictDiscoveryResult, OctopusImportPreviewPlanDto>(
                previewValidator.Validate);
        harness.Nodes.DeploymentAction.GetSource<OctopusDeploymentActionDto>()
            .Packages.Single().FeedId = "Feeds-Missing";
        harness.Nodes.DeploymentProcess.GetSource<OctopusDeploymentProcessDto>()
            .Steps.Single().Actions.Single().Packages.Single().FeedId = "Feeds-Missing";

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        result.Result.Diagnostics.ShouldContain(diagnostic =>
            diagnostic.Code == OctopusImportConfirmationDiagnosticCodes.MissingReleasePackageFeedMapping);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(0);
        harness.Mediator.Invocations.ShouldNotContain(invocation =>
            invocation.Method.Name == nameof(IMediator.SendAsync));
    }

    [Fact]
    public async Task ConfirmAsync_WhenTransactionFails_RollsBackAndPersistsFailedSessionResult()
    {
        // A plan failure (stale against the destination): importing the same plan again would fail the same way, so it ends Failed.
        var harness = CreateMinimalHarness(throwAfterAction: true, includeReusedEnvironment: true);
        harness.TransactionExecutor.AfterActionException = new OctopusImportStalePlanException("Project", "Projects-1");

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        result.Result.Succeeded.ShouldBeFalse();
        harness.SessionService.CurrentSession.State.ShouldBe(OctopusImportSessionState.Failed);
        harness.SessionService.RecordResultCalls.ShouldBe(2);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(1);

        var recorded = harness.SessionService.RecordedResult;
        recorded.ShouldNotBeNull();
        recorded.Succeeded.ShouldBeFalse();
        recorded.Diagnostics.ShouldContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.TransactionRolledBack);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.ProjectGroup.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Failed);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.ProjectGroup.SourceId).DestinationId.ShouldBeNull();
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.Environment.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Reused);
        recorded.Resources.Single(r => r.SourceId == harness.Nodes.Project.SourceId).OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Failed);
        recorded.Resources.ShouldNotContain(r => r.OutcomeState == OctopusImportResourceOutcomeState.Pending);
        recorded.IdMappings.Count.ShouldBe(1);
        recorded.IdMappings.Single().SourceId.ShouldBe(harness.Nodes.Environment.SourceId);
    }

    [Fact]
    public async Task ConfirmAsync_WhenResultInitializationFailsAfterAdmission_PersistsFailedSession()
    {
        var harness = CreateMinimalHarness();
        harness.Request.PreviewPlan.Resources = null;

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        result.Result.Succeeded.ShouldBeFalse();
        result.Result.Diagnostics.ShouldContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.TransactionRolledBack);
        harness.SessionService.TryStartConfirmationCalls.ShouldBe(1);
        harness.SessionService.RecordResultCalls.ShouldBe(1);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(0);
    }

    [Fact]
    public async Task ConfirmAsync_WhenConfirmationValidationFindsStalePlan_DoesNotExecuteCommands()
    {
        var harness = CreateMinimalHarness();
        harness.PreviewValidator
            .Setup(v => v.Validate(
                It.IsAny<OctopusResourceGraph>(),
                It.IsAny<OctopusImportDependencyPlan>(),
                It.IsAny<OctopusImportConflictDiscoveryResult>(),
                It.IsAny<OctopusImportPreviewPlanDto>()))
            .Returns(new OctopusImportValidationResultDto
            {
                Diagnostics =
                [
                    new OctopusImportDiagnosticDto
                    {
                        Severity = OctopusImportCompatibilitySeverity.Blocker,
                        Code = OctopusImportPreviewDiagnosticCodes.StalePreviewPlan,
                        Message = "The destination resource changed after preview."
                    }
                ]
            });

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        result.Result.Succeeded.ShouldBeFalse();
        result.Result.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.StalePreviewPlan);
        result.Result.Diagnostics.ShouldContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.ValidationBlockedConfirmation);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(0);
        harness.Mediator.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task ConfirmAsync_WhenAdmissionIsRejected_ReturnsCurrentImportingSessionWithoutRunningTransaction()
    {
        var harness = CreateMinimalHarness(admissionShouldSucceed: false);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Importing);
        harness.SessionService.CurrentSession.State.ShouldBe(OctopusImportSessionState.Importing);
        harness.SessionService.TryStartConfirmationCalls.ShouldBe(1);
        harness.SessionService.RecordResultCalls.ShouldBe(0);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(0);
    }

    [Fact]
    public async Task ConfirmAsync_AllowsOneConcurrentConfirmationAndReturnsImportingToTheOtherCaller()
    {
        var harness = CreateMinimalHarness(withTransactionGate: true);

        var first = harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);
        await harness.TransactionExecutor.Entered.Task.ConfigureAwait(false);

        var second = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None).ConfigureAwait(false);
        second.State.ShouldBe(OctopusImportSessionState.Importing);

        harness.TransactionExecutor.Release.TrySetResult(true);
        var firstResult = await first.ConfigureAwait(false);

        firstResult.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.SessionService.CurrentSession.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.SessionService.TryStartConfirmationCalls.ShouldBe(1);
        harness.SessionService.RecordResultCalls.ShouldBe(1);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(1);
    }

    [Fact]
    public async Task ConfirmAsync_IsIdempotentAfterSuccess()
    {
        var harness = CreateMinimalHarness();

        var first = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);
        var second = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        first.State.ShouldBe(OctopusImportSessionState.Succeeded);
        second.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.SessionService.CurrentSession.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.SessionService.TryStartConfirmationCalls.ShouldBe(1);
        harness.SessionService.RecordResultCalls.ShouldBe(1);
        harness.TransactionExecutor.ExecuteCalls.ShouldBe(1);
    }

    // ── Library variable set name lock ───────────────────────────────────────────────────────────

    [Fact]
    public async Task ConfirmAsync_LibraryNameTakenAfterPreview_FailsCleanlyAndNeverSendsTheCreate()
    {
        var nameLock = new Mock<IOctopusImportLibraryVariableSetNameLock>();
        nameLock.Setup(l => l.LockNameAndFindExistingAsync(7, "Zeta Lib", It.IsAny<CancellationToken>())).ReturnsAsync(42);
        var harness = CreateLibraryHarness(nameLock);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        result.Result.Succeeded.ShouldBeFalse();

        var library = result.Result.Resources.Single(r => r.SourceId == "LibraryVariableSets-1");
        var diagnostic = library.Diagnostics.Single(d => d.Code == OctopusImportConfirmationDiagnosticCodes.LibraryVariableSetCreatedConcurrently);

        library.OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Failed);
        diagnostic.Severity.ShouldBe(OctopusImportCompatibilitySeverity.Blocker);
        diagnostic.Message.ShouldContain("'Zeta Lib'");
        diagnostic.Message.ShouldContain("id 42");
        result.Result.Diagnostics.ShouldContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.LibraryVariableSetCreatedConcurrently);
        result.Result.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.ResourceExecutionFailed);
        harness.Mediator.Verify(m => m.SendAsync<CreateVariableSetCommand, CreateVariableSetResponse>(It.IsAny<CreateVariableSetCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmAsync_NameStillFree_CreatesEveryPlannedLibrary()
    {
        var harness = CreateLibraryHarness(new Mock<IOctopusImportLibraryVariableSetNameLock>());

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.Mediator.Verify(m => m.SendAsync<CreateVariableSetCommand, CreateVariableSetResponse>(It.Is<CreateVariableSetCommand>(c => c.Name == "Zeta Lib" || c.Name == "Alpha Lib"), It.IsAny<CancellationToken>()), Times.Exactly(2));
        harness.Mediator.Verify(m => m.SendAsync<CreateVariableSetCommand, CreateVariableSetResponse>(It.Is<CreateVariableSetCommand>(c => c.Name == "Kept Lib"), It.IsAny<CancellationToken>()), Times.Never);
    }

    // Locks taken one library at a time, in dependency order, let two confirmations hold the same names
    // in opposite order and deadlock. Every created name is locked in ONE call before the first write.
    [Fact]
    public async Task ConfirmAsync_LocksEveryCreatedLibraryNameUpFrontBeforeAnyWrite_AndNeverLocksAReusedOne()
    {
        var nameLock = new Mock<IOctopusImportLibraryVariableSetNameLock>();
        TestHarness harness = null;
        List<string> lockedNames = null;
        var mediatorCallsWhenLocked = -1;

        nameLock
            .Setup(l => l.LockNamesAsync(7, It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()))
            .Callback<int, IEnumerable<string>, CancellationToken>((_, names, _) =>
            {
                lockedNames = names.ToList();
                mediatorCallsWhenLocked = harness.Mediator.Invocations.Count;
            })
            .Returns(Task.CompletedTask);

        harness = CreateLibraryHarness(nameLock);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        nameLock.Verify(l => l.LockNamesAsync(7, It.IsAny<IEnumerable<string>>(), It.IsAny<CancellationToken>()), Times.Once);
        lockedNames.ShouldBe(["Zeta Lib", "Alpha Lib"], ignoreOrder: true);
        mediatorCallsWhenLocked.ShouldBe(0, customMessage: "names must be locked before the import writes anything");
    }

    [Theory]
    [InlineData(new[] { "Zeta", "Alpha" }, new[] { "alpha", "zeta" })]
    [InlineData(new[] { "Alpha", "Zeta" }, new[] { "alpha", "zeta" })]
    [InlineData(new[] { " Shared ", "shared", "SHARED" }, new[] { "shared" })]
    [InlineData(new[] { "b", null, "", "a" }, new[] { "", "a", "b" })]
    [InlineData(new string[0], new string[0])]
    public void NameLock_LockOrder_IsDistinctNormalisedAndOrdinalSoEverySessionLocksInTheSameOrder(string[] names, string[] expected)
    {
        OctopusImportLibraryVariableSetNameLock.LockOrder(names).ShouldBe(expected);
    }

    [Fact]
    public async Task ConfirmAsync_CreatesTeamThroughTeamService_NeverThroughTheSystemScopedCreateTeamCommand()
    {
        var nodes = BuildMinimalNodes();
        var team = Node("Teams-1", OctopusResourceKind.Team, OctopusDocumentKind.Team, "Approvers", new OctopusTeamDto { Id = "Teams-1", Name = "Approvers", Description = null, MemberUserIds = ["Users-1", "Users-2"] }, null);
        var harness = CreateHarness(nodes, BuildDependencyPlan([team]), BuildPreviewPlan([team]), admissionShouldSucceed: true, throwAfterAction: false, withTransactionGate: false);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.TeamService.Verify(s => s.CreateAsync(It.Is<CreateTeamCommand>(c => c.Name == "Approvers" && c.Description == string.Empty && c.SpaceId == nodes.DestinationSpaceId), It.IsAny<CancellationToken>()), Times.Once);
        harness.Mediator.Verify(m => m.SendAsync<CreateTeamCommand, CreateTeamResponse>(It.IsAny<CreateTeamCommand>(), It.IsAny<CancellationToken>()), Times.Never);

        var outcome = harness.SessionService.RecordedResult.Resources.Single(r => r.SourceId == "Teams-1");
        outcome.OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Created);
        outcome.DestinationId.ShouldBe(900);
        outcome.Diagnostics.Single(d => d.Code == OctopusImportConfirmationDiagnosticCodes.TeamCreatedWithoutMembers).Message.ShouldContain("administrator");
    }

    [Fact]
    public async Task ConfirmAsync_WhenTeamServiceReturnsNoId_FailsAndRollsBack()
    {
        var nodes = BuildMinimalNodes();
        var team = Node("Teams-1", OctopusResourceKind.Team, OctopusDocumentKind.Team, "Approvers", new OctopusTeamDto { Id = "Teams-1", Name = "Approvers" }, null);
        var harness = CreateHarness(nodes, BuildDependencyPlan([team]), BuildPreviewPlan([team]), admissionShouldSucceed: true, throwAfterAction: false, withTransactionGate: false);
        harness.TeamService.Setup(s => s.CreateAsync(It.IsAny<CreateTeamCommand>(), It.IsAny<CancellationToken>())).ReturnsAsync(new TeamDto { Id = 0 });

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        harness.SessionService.RecordedResult.Diagnostics.ShouldContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.TransactionRolledBack);
    }

    public static IEnumerable<object[]> EveryPreviewAction()
        => Enum.GetValues<OctopusImportPreviewAction>().Select(action => new object[] { action });

    [Theory]
    [MemberData(nameof(EveryPreviewAction))]
    public async Task EveryPreviewAction_HasExplicitCase(OctopusImportPreviewAction action)
    {
        var nodes = BuildMinimalNodes();
        var ordered = new List<OctopusResourceNode> { nodes.Environment };
        var preview = BuildPreviewPlan(ordered);
        preview.Resources.Single().PreviewAction = action;
        preview.Resources.Single().DestinationId = 200;
        var harness = CreateHarness(nodes, BuildDependencyPlan(ordered), preview, admissionShouldSucceed: true, throwAfterAction: false, withTransactionGate: false);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.Result.Diagnostics.ShouldNotContain(d => d.Message == $"Preview action '{action}' is not supported by confirmation.");
    }

    [Theory]
    [InlineData(321)]    // a destination id the source map never recorded (e.g. another space's project)
    [InlineData(null)]   // no destination and no owner verified as already imported in this confirmation
    public async Task AlreadyImported_NotBackedBySourceMap_FailsClosed(int? destinationId)
    {
        var nodes = BuildMinimalNodes();
        var ordered = new List<OctopusResourceNode> { nodes.Environment };
        var preview = BuildPreviewPlan(ordered);
        preview.Resources.Single().PreviewAction = OctopusImportPreviewAction.AlreadyImported;
        preview.Resources.Single().DestinationId = destinationId;
        var harness = CreateHarness(nodes, BuildDependencyPlan(ordered), preview, admissionShouldSucceed: true, throwAfterAction: false, withTransactionGate: false);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        AssertRejectedAsNotImportedBefore(result, harness, nodes.Environment.SourceId);
    }

    [Fact]
    public async Task AlreadyImportedChild_WhoseOwnerOnlyTheClientMarkedImported_FailsClosed()
    {
        var nodes = BuildMinimalNodes();
        var channel = Node("Channels-1", OctopusResourceKind.Channel, OctopusDocumentKind.Channel, "Hotfix", new OctopusChannelDto { Id = "Channels-1", Name = "Hotfix", ProjectId = "Projects-1" }, nodes.Project.SourceId);
        var preview = BuildPreviewPlan([nodes.Project, channel]);
        preview.Resources.ForEach(r => r.PreviewAction = OctopusImportPreviewAction.AlreadyImported);
        var harness = CreateHarness(nodes, BuildDependencyPlan([channel]), preview, admissionShouldSucceed: true, throwAfterAction: false, withTransactionGate: false);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        AssertRejectedAsNotImportedBefore(result, harness, channel.SourceId);
    }

    private static void AssertRejectedAsNotImportedBefore(OctopusImportSessionDto result, TestHarness harness, string sourceId)
    {
        result.State.ShouldBe(OctopusImportSessionState.Failed);
        var outcome = harness.SessionService.RecordedResult.Resources.Single(r => r.SourceId == sourceId);
        outcome.OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Failed);
        outcome.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.StalePreviewPlan);
        harness.SessionService.RecordedResult.IdMappings.ShouldBeEmpty();
        harness.Mediator.Invocations.ShouldNotContain(invocation => invocation.Method.Name == nameof(IMediator.SendAsync));
    }

    [Fact]
    public async Task Update_IsRejectedExplicitlyUntilHistoryUpdatesAreWired()
    {
        var nodes = BuildMinimalNodes();
        var ordered = new List<OctopusResourceNode> { nodes.Environment };
        var preview = BuildPreviewPlan(ordered);
        preview.Resources.Single().PreviewAction = OctopusImportPreviewAction.Update;
        preview.Resources.Single().DestinationId = 200;
        var harness = CreateHarness(nodes, BuildDependencyPlan(ordered), preview, admissionShouldSucceed: true, throwAfterAction: false, withTransactionGate: false);

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        result.Result.Diagnostics.ShouldContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.ResourceActionUnsupported && d.Message.Contains("Updating an imported Octopus Environment"));
    }

    [Fact]
    public async Task MarkRolledBack_ConvertsUpdated_KeepsItsPreExistingDestination()
    {
        var harness = CreateMinimalHarness(throwAfterAction: true);
        harness.TransactionExecutor.AfterActionException = new OctopusImportStalePlanException("Project", "Projects-1");
        var project = harness.Request.PreviewPlan.Resources.Single(r => r.SourceId == harness.Nodes.Project.SourceId);
        project.PreviewAction = OctopusImportPreviewAction.Update;
        project.OutcomeState = OctopusImportResourceOutcomeState.Updated;
        project.DestinationId = 1001;

        var result = await harness.Sut.ConfirmAsync(harness.Request, CancellationToken.None);

        result.State.ShouldBe(OctopusImportSessionState.Failed);
        var recorded = harness.SessionService.RecordedResult.Resources.Single(r => r.SourceId == harness.Nodes.Project.SourceId);
        recorded.OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Failed);
        // The updated row existed before the import and survives the rollback, so its id stays visible.
        recorded.DestinationId.ShouldBe(1001);
        recorded.Diagnostics.ShouldContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.TransactionRolledBack);
        // An already-updated resource is completed: confirmation never runs its action again.
        recorded.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.ResourceActionUnsupported);
    }

    private static TestHarness CreateMinimalHarness(
        bool admissionShouldSucceed = true,
        bool throwAfterAction = false,
        bool withTransactionGate = false,
        bool includeReusedEnvironment = false,
        IOctopusImportConfirmationHeartbeat heartbeat = null,
        TimeProvider time = null,
        IOctopusImportConfirmationProgress progress = null)
    {
        var nodes = BuildMinimalNodes();
        return CreateHarness(
            nodes,
            BuildDependencyPlan(nodes.MinimalOrderedResources),
            BuildPreviewPlan(
                nodes.MinimalOrderedResources,
                reusedResources: includeReusedEnvironment ? [nodes.Environment] : null),
            admissionShouldSucceed,
            throwAfterAction,
            withTransactionGate,
            heartbeat: heartbeat,
            time: time,
            progress: progress);
    }

    private static TestHarness CreateLibraryHarness(Mock<IOctopusImportLibraryVariableSetNameLock> nameLock)
    {
        var nodes = BuildMinimalNodes();
        var zeta = LibraryNode("LibraryVariableSets-1", "Zeta Lib");
        var alpha = LibraryNode("LibraryVariableSets-2", "Alpha Lib");
        var kept = LibraryNode("LibraryVariableSets-3", "Kept Lib");
        var ordered = new List<OctopusResourceNode> { nodes.ProjectGroup, nodes.Environment, zeta, alpha, kept, nodes.Project };
        var libraryNodes = nodes with { MinimalOrderedResources = ordered, RichOrderedResources = ordered };

        var harness = CreateHarness(libraryNodes, BuildDependencyPlan(ordered), BuildPreviewPlan(ordered, reusedResources: [kept]), admissionShouldSucceed: true, throwAfterAction: false, withTransactionGate: false, nameLock: nameLock.Object);

        harness.Mediator
            .Setup(m => m.SendAsync<CreateVariableSetCommand, CreateVariableSetResponse>(It.IsAny<CreateVariableSetCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateVariableSetCommand command, CancellationToken _) => new CreateVariableSetResponse { Data = new CreateVariableSetResponseData { VariableSet = new VariableSetDto { Id = 300 + command.Name.Length, OwnerId = 400 + command.Name.Length, Name = command.Name } } });

        return harness;
    }

    // A library exported without its variables document: confirmation creates it empty, so no variable mapper is involved.
    private static OctopusResourceNode LibraryNode(string sourceId, string name)
        => Node(sourceId, OctopusResourceKind.LibraryVariableSet, OctopusDocumentKind.LibraryVariableSet, name, new OctopusLibraryVariableSetDto { Id = sourceId, Name = name, VariableSetId = $"variableset-{sourceId}", ContentType = "Variables" }, null);

    private static TestHarness CreateRichHarness()
    {
        var nodes = BuildRichNodes();
        return CreateHarness(
            nodes,
            BuildDependencyPlan(nodes.RichOrderedResources),
            BuildPreviewPlan(nodes.RichOrderedResources, reusedResources: [nodes.Environment]),
            admissionShouldSucceed: true,
            throwAfterAction: false,
            withTransactionGate: false);
    }

    private static TestHarness CreateHarness(
        ScenarioNodes nodes,
        OctopusImportDependencyPlan dependencyPlan,
        OctopusImportPreviewPlanDto previewPlan,
        bool admissionShouldSucceed,
        bool throwAfterAction,
        bool withTransactionGate,
        IOctopusImportLibraryVariableSetNameLock nameLock = null,
        IOctopusImportSourceMapDataProvider sourceMap = null,
        IOctopusImportHistoryDetailsStore detailsStore = null,
        IOctopusExportSecretsAccessor secretsAccessor = null,
        Squid.Core.Services.Deployments.Variables.IVariableService variableService = null,
        Squid.Core.Services.Deployments.ExternalFeeds.IExternalFeedService externalFeedService = null,
        string graphInstallationId = InstallationId,
        IEnumerable<Squid.Core.Services.OctopusImport.ChildInsert.IOctopusImportChildInserter> childInserters = null,
        IOctopusImportConfirmationHeartbeat heartbeat = null,
        TimeProvider time = null,
        IOctopusImportConfirmationProgress progress = null)
    {
        var sessionService = new TestOctopusImportSessionService(
            nodes.SessionId,
            nodes.DestinationSpaceId,
            previewPlan)
        {
            AdmissionShouldSucceed = admissionShouldSucceed
        };

        var transactionExecutor = new TestOctopusImportTransactionExecutor
        {
            ThrowAfterAction = throwAfterAction,
            UseGate = withTransactionGate,
            Sessions = sessionService
        };

        var projectMapper = new Mock<IOctopusImportProjectMapper>();
        var environmentMapper = new Mock<IOctopusImportEnvironmentMapper>();
        var lifecycleMapper = new Mock<IOctopusImportLifecycleMapper>();
        var feedMapper = new Mock<IOctopusImportFeedMapper>();
        var variableMapper = new Mock<IOctopusImportVariableMapper>();
        var processMapper = new Mock<IOctopusImportDeploymentProcessMapper>();
        var shellMapper = new Mock<IOctopusImportExternalResourceShellMapper>();
        var deploymentHistoryImporter = new Mock<IOctopusImportDeploymentHistoryImporter>();
        var mediator = new Mock<IMediator>();
        var projectDataProvider = new Mock<IProjectDataProvider>();
        var channelDataProvider = new Mock<IChannelDataProvider>();
        var conflictDiscoveryService = new Mock<IOctopusImportConflictDiscoveryService>();
        var previewValidator = new Mock<IOctopusImportPreviewValidator>();
        var teamService = new Mock<ITeamService>();

        teamService
            .Setup(s => s.CreateAsync(It.IsAny<CreateTeamCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((CreateTeamCommand command, CancellationToken _) => new TeamDto { Id = 900, Name = command.Name, SpaceId = command.SpaceId });

        conflictDiscoveryService
            .Setup(s => s.DiscoverAsync(nodes.DestinationSpaceId, It.IsAny<OctopusResourceGraph>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctopusImportConflictDiscoveryResult([]));

        previewValidator
            .Setup(v => v.Validate(It.IsAny<OctopusResourceGraph>(), It.IsAny<OctopusImportDependencyPlan>(), It.IsAny<OctopusImportConflictDiscoveryResult>(), It.IsAny<OctopusImportPreviewPlanDto>()))
            .Returns(new OctopusImportValidationResultDto());

        SetupMappers(
            nodes,
            projectMapper,
            environmentMapper,
            lifecycleMapper,
            feedMapper,
            variableMapper,
            processMapper,
            shellMapper,
            nodes.DestinationSpaceId);

        SetupMediatorResponses(
            mediator,
            nodes,
            projectDataProvider,
            channelDataProvider);

        var orchestrator = new OctopusImportConfirmationOrchestrator(
            sessionService,
            conflictDiscoveryService.Object,
            previewValidator.Object,
            transactionExecutor,
            projectMapper.Object,
            environmentMapper.Object,
            lifecycleMapper.Object,
            feedMapper.Object,
            variableMapper.Object,
            processMapper.Object,
            shellMapper.Object,
            deploymentHistoryImporter.Object,
            nameLock ?? Mock.Of<IOctopusImportLibraryVariableSetNameLock>(),
            projectDataProvider.Object,
            channelDataProvider.Object,
            mediator.Object,
            teamService.Object,
            sourceMap,
            detailsStore,
            secretsAccessor,
            variableService,
            externalFeedService,
            childInserters,
            destinationDataProvider: VariableRowsOf(nodes).Object,
            heartbeat: heartbeat,
            time: time ?? new ImmediateTime(),
            resilience: new OctopusImportConfirmationResilienceOptions(),
            progress: progress);

        return new TestHarness(
            orchestrator,
            sessionService,
            transactionExecutor,
            projectMapper,
            environmentMapper,
            lifecycleMapper,
            feedMapper,
            variableMapper,
            processMapper,
            shellMapper,
            deploymentHistoryImporter,
            mediator,
            projectDataProvider,
            channelDataProvider,
            previewValidator,
            teamService,
            nodes,
            dependencyPlan,
            previewPlan,
            new OctopusImportConfirmationRequest(
                nodes.SessionId,
                nodes.DestinationSpaceId,
                new OctopusResourceGraph(dependencyPlan.OrderedResources, [], [], []) { InstallationId = graphInstallationId },
                dependencyPlan,
                previewPlan));
    }

    private static void SetupMappers(
        ScenarioNodes nodes,
        Mock<IOctopusImportProjectMapper> projectMapper,
        Mock<IOctopusImportEnvironmentMapper> environmentMapper,
        Mock<IOctopusImportLifecycleMapper> lifecycleMapper,
        Mock<IOctopusImportFeedMapper> feedMapper,
        Mock<IOctopusImportVariableMapper> variableMapper,
        Mock<IOctopusImportDeploymentProcessMapper> processMapper,
        Mock<IOctopusImportExternalResourceShellMapper> shellMapper,
        int destinationSpaceId)
    {
        projectMapper
            .Setup(m => m.MapToCreateOrUpdateModel(
                It.IsAny<OctopusResourceNode>(),
                It.IsAny<OctopusImportIdMap>(),
                destinationSpaceId,
                It.IsAny<OctopusDeploymentSettingsDto>(),
                It.IsAny<OctopusChannelDto>()))
            .Returns((OctopusResourceNode projectResource, OctopusImportIdMap idMap, int spaceId, OctopusDeploymentSettingsDto deploymentSettings, OctopusChannelDto defaultChannel) =>
            {
                var project = projectResource.GetSource<OctopusProjectDto>();
                return new OctopusImportProjectMappingResult(
                    new CreateOrUpdateProjectModel
                    {
                        Name = project.Name,
                        Slug = project.Slug,
                        SpaceId = spaceId,
                        ProjectGroupId = 11,
                        LifecycleId = 13,
                        IncludedLibraryVariableSetIds = []
                    },
                    []);
            });

        environmentMapper
            .Setup(m => m.MapToCreateModel(It.IsAny<OctopusResourceNode>(), destinationSpaceId))
            .Returns((OctopusResourceNode resource, int spaceId) =>
            {
                var source = resource.GetSource<OctopusEnvironmentDto>();
                return new OctopusImportEnvironmentMappingResult(
                    new CreateEnvironmentCommand
                    {
                        SpaceId = spaceId,
                        Name = source.Name,
                        Slug = source.Slug,
                        Description = source.Description,
                        SortOrder = source.SortOrder,
                        UseGuidedFailure = source.UseGuidedFailure ?? false,
                        AllowDynamicInfrastructure = source.AllowDynamicInfrastructure ?? false
                    },
                    []);
            });

        lifecycleMapper
            .Setup(m => m.MapToCreateOrUpdateModel(It.IsAny<OctopusResourceNode>(), It.IsAny<OctopusImportIdMap>(), destinationSpaceId))
            .Returns((OctopusResourceNode resource, OctopusImportIdMap idMap, int spaceId) =>
            {
                var source = resource.GetSource<OctopusLifecycleDto>();
                return new OctopusImportLifecycleMappingResult(
                    new CreateOrUpdateLifeCycleModel
                    {
                        Lifecycle = new LifeCycleModel
                        {
                            Name = source.Name,
                            Slug = source.Slug,
                            SpaceId = spaceId
                        },
                        Phases = [new LifecyclePhaseModel { Name = "Phase 1", SortOrder = 1 }]
                    },
                    []);
            });

        feedMapper
            .Setup(m => m.MapToCreateCommand(It.IsAny<OctopusResourceNode>(), destinationSpaceId))
            .Returns(new OctopusImportFeedMappingResult(null, null, [], []));

        variableMapper
            .Setup(m => m.MapToUpdateCommand(
                It.IsAny<OctopusResourceNode>(),
                It.IsAny<OctopusImportIdMap>(),
                It.IsAny<int>(),
                destinationSpaceId,
                nodes.Project.Name,
                null))
            .Returns((OctopusResourceNode resource, OctopusImportIdMap idMap, int destinationVariableSetId, int spaceId, string name, string description) =>
            {
                var source = resource.GetSource<OctopusVariableSetDto>();
                return new OctopusImportVariableMappingResult(
                    null,
                    new UpdateVariableSetCommand
                    {
                        Id = destinationVariableSetId,
                        Name = name,
                        OwnerId = 1001,
                        OwnerType = VariableSetOwnerType.Project,
                        SpaceId = spaceId,
                        Variables = source.Variables.Select(variable => new VariableModel
                        {
                            Name = variable.Name,
                            Value = variable.Value,
                            Type = Enum.TryParse<VariableType>(variable.Type, true, out var parsedType)
                                ? parsedType
                                : VariableType.String
                        }).ToList()
                    },
                    [],
                    []);
            });

        processMapper
            .Setup(m => m.MapToCreateStepCommands(It.IsAny<OctopusResourceNode>(), It.IsAny<OctopusImportIdMap>(), destinationSpaceId, It.IsAny<IReadOnlyDictionary<string, OctopusActionTemplateDto>>()))
            .Returns((OctopusResourceNode resource, OctopusImportIdMap idMap, int spaceId, IReadOnlyDictionary<string, OctopusActionTemplateDto> _) =>
            {
                var source = resource.GetSource<OctopusDeploymentProcessDto>();
                var step = source.Steps.Single();
                var action = step.Actions.Single();
                idMap.TryGetDestinationId(source.Id, OctopusResourceKind.DeploymentProcess.ToString(), out var processId).ShouldBeTrue();

                return new OctopusImportDeploymentProcessMappingResult(
                    [
                        new OctopusImportDeploymentStepCommandMapping(
                            step.Id,
                            step.Name,
                            0,
                            new CreateDeploymentStepCommand
                            {
                                ProcessId = processId,
                                SpaceId = spaceId,
                                Step = new CreateOrUpdateDeploymentStepModel
                                {
                                    Name = step.Name,
                                    StepType = "Action",
                                    Actions =
                                    [
                                        new CreateOrUpdateDeploymentActionModel
                                        {
                                            Name = action.Name,
                                            ActionType = "Squid.Script"
                                        }
                                    ]
                                }
                            },
                            [
                                new OctopusImportDeploymentActionModelMapping(
                                    action.Id,
                                    action.Name,
                                    0,
                                    new CreateOrUpdateDeploymentActionModel
                                    {
                                        Name = action.Name,
                                        ActionType = "Squid.Script"
                                    })
                            ])
                    ],
                    []);
            });

        shellMapper
            .Setup(m => m.MapAccountToCreateCommand(It.IsAny<OctopusResourceNode>(), It.IsAny<OctopusImportIdMap>(), destinationSpaceId))
            .Returns(new OctopusImportAccountShellMappingResult(null, [], []));
        shellMapper
            .Setup(m => m.MapCertificateToManualShell(It.IsAny<OctopusResourceNode>()))
            .Returns(new OctopusImportCertificateShellMappingResult(new OctopusImportCertificateShell(string.Empty, null, false, null, null, false), [], []));
        shellMapper
            .Setup(m => m.MapTargetToManualShell(It.IsAny<OctopusResourceNode>(), It.IsAny<OctopusImportIdMap>(), destinationSpaceId))
            .Returns(new OctopusImportTargetShellMappingResult(new OctopusImportTargetShell(string.Empty, false, Array.Empty<string>(), Array.Empty<int>(), null, new Dictionary<string, string>(), true), [], []));
    }

    private static void SetupMediatorResponses(
        Mock<IMediator> mediator,
        ScenarioNodes nodes,
        Mock<IProjectDataProvider> projectDataProvider,
        Mock<IChannelDataProvider> channelDataProvider)
    {
        mediator
            .Setup(m => m.SendAsync<CreateProjectGroupCommand, CreateProjectGroupResponse>(It.IsAny<CreateProjectGroupCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateProjectGroupResponse
            {
                Data = new ProjectGroupDto
                {
                    Id = 11,
                    Name = nodes.ProjectGroup.Name,
                    Slug = nodes.ProjectGroup.GetSource<OctopusProjectGroupDto>().Slug,
                    SpaceId = nodes.DestinationSpaceId
                }
            });

        mediator
            .Setup(m => m.SendAsync<CreateEnvironmentCommand, CreateEnvironmentResponse>(It.IsAny<CreateEnvironmentCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateEnvironmentResponse
            {
                Data = new CreateEnvironmentResponseData
                {
                    Environment = new EnvironmentDto
                    {
                        Id = 12,
                        Name = nodes.Environment.Name,
                        Slug = nodes.Environment.GetSource<OctopusEnvironmentDto>().Slug,
                        SpaceId = nodes.DestinationSpaceId
                    }
                }
            });

        mediator
            .Setup(m => m.SendAsync<CreateProjectCommand, CreateProjectResponse>(It.IsAny<CreateProjectCommand>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreateProjectResponse
            {
                Data = new ProjectDto
                {
                    Id = 1001,
                    Name = nodes.Project.Name,
                    Slug = nodes.Project.GetSource<OctopusProjectDto>().Slug,
                    SpaceId = nodes.DestinationSpaceId,
                    VariableSetId = 1002,
                    DeploymentProcessId = 1003
                }
            });

        if (nodes.Lifecycle != null)
        {
            mediator
                .Setup(m => m.SendAsync<CreateLifeCycleCommand, CreateLifeCycleResponse>(It.IsAny<CreateLifeCycleCommand>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CreateLifeCycleResponse
                {
                    Data = new CreateLifeCycleResponseData
                    {
                        LifecyclePhase = new LifecycleDetailDto
                        {
                            Lifecycle = new LifeCycleDto
                            {
                                Id = 13,
                                Name = nodes.Lifecycle.Name,
                                Slug = nodes.Lifecycle.GetSource<OctopusLifecycleDto>().Slug,
                                SpaceId = nodes.DestinationSpaceId
                            },
                            Phases =
                            [
                                new LifecyclePhaseDto
                                {
                                    Id = 14,
                                    LifecycleId = 13,
                                    Name = nodes.LifecyclePhase.Name,
                                    SortOrder = 1
                                }
                            ]
                        }
                    }
                });
        }

        if (nodes.VariableSet != null)
        {
            mediator
                .Setup(m => m.SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(It.IsAny<UpdateVariableSetCommand>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new UpdateVariableSetResponse
                {
                    Data = new UpdateVariableSetResponseData
                    {
                        VariableSet = new VariableSetDto
                        {
                            Id = 1002,
                            Name = nodes.VariableSet.Name,
                            OwnerId = 1001,
                            OwnerType = VariableSetOwnerType.Project,
                            SpaceId = nodes.DestinationSpaceId
                        }
                    }
                });
        }

        if (nodes.DeploymentProcess != null)
        {
            mediator
                .Setup(m => m.SendAsync<CreateDeploymentStepCommand, CreateDeploymentStepResponse>(It.IsAny<CreateDeploymentStepCommand>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CreateDeploymentStepResponse
                {
                    Data = new DeploymentStepDto
                    {
                        Id = 1006,
                        ProcessId = 1003,
                        Name = nodes.DeploymentStep.Name,
                        Actions =
                        [
                            new DeploymentActionDto
                            {
                                Id = 1007,
                                StepId = 1006,
                                Name = nodes.DeploymentAction.Name,
                                ActionType = "Squid.Script"
                            }
                        ]
                    }
                });
        }

        if (nodes.Release != null)
        {
            mediator
                .Setup(m => m.SendAsync<CreateReleaseCommand, CreateReleaseResponse>(It.IsAny<CreateReleaseCommand>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(new CreateReleaseResponse
                {
                    Data = new ReleaseDto
                    {
                        Id = 1009,
                        ProjectId = 1001,
                        ChannelId = 1008,
                        SpaceId = nodes.DestinationSpaceId,
                        Version = nodes.Release.GetSource<OctopusReleaseDto>().Version
                    }
                });
        }

        if (nodes.Channel != null)
        {
            channelDataProvider
                .Setup(p => p.GetDefaultChannelByProjectIdAsync(1001, It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Channel
                {
                    Id = 1008,
                    Name = "Default",
                    Description = "Default",
                    ProjectId = 1001,
                    LifecycleId = null,
                    SpaceId = nodes.DestinationSpaceId,
                    Slug = "default",
                    IsDefault = true
                });

            channelDataProvider
                .Setup(p => p.UpdateChannelAsync(It.IsAny<Channel>(), false, It.IsAny<CancellationToken>()))
                .Callback<Channel, bool, CancellationToken>((channel, forceSave, cancellationToken) => nodes.ChannelUpdate.Captured = CloneChannel(channel))
                .Returns(Task.CompletedTask);
        }

        projectDataProvider
            .Setup(p => p.GetProjectByIdAsync(1001, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Project
            {
                Id = 1001,
                Name = nodes.Project.Name,
                Slug = nodes.Project.GetSource<OctopusProjectDto>().Slug,
                SpaceId = nodes.DestinationSpaceId,
                VariableSetId = 1002,
                DeploymentProcessId = 1003
            });
    }

    private static ScenarioNodes BuildMinimalNodes()
    {
        var destinationSpaceId = 7;
        var sessionId = Guid.NewGuid();

        var projectGroup = Node(
            "ProjectsGroups-1",
            OctopusResourceKind.ProjectGroup,
            OctopusDocumentKind.ProjectGroup,
            "Project Group",
            new OctopusProjectGroupDto
            {
                Id = "ProjectsGroups-1",
                Name = "Project Group",
                Slug = "project-group"
            },
            null);

        var environment = Node(
            "Environments-1",
            OctopusResourceKind.Environment,
            OctopusDocumentKind.Environment,
            "Production",
            new OctopusEnvironmentDto
            {
                Id = "Environments-1",
                Name = "Production",
                Slug = "production"
            },
            null);

        var project = Node(
            "Projects-1",
            OctopusResourceKind.Project,
            OctopusDocumentKind.Project,
            "App",
            new OctopusProjectDto
            {
                Id = "Projects-1",
                Name = "App",
                Slug = "app",
                VariableSetId = "VariableSets-1",
                DeploymentProcessId = "DeploymentProcesses-1",
                ProjectGroupId = "ProjectsGroups-1",
                LifecycleId = "Lifecycles-1"
            },
            null);

        var ordered = new List<OctopusResourceNode> { projectGroup, environment, project };

        return new ScenarioNodes(
            sessionId,
            destinationSpaceId,
            projectGroup,
            environment,
            null,
            null,
            project,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            null,
            ordered,
            ordered,
            null);
    }

    private static ScenarioNodes BuildRichNodes()
    {
        var destinationSpaceId = 7;
        var sessionId = Guid.NewGuid();

        var projectGroup = Node(
            "ProjectsGroups-1",
            OctopusResourceKind.ProjectGroup,
            OctopusDocumentKind.ProjectGroup,
            "Project Group",
            new OctopusProjectGroupDto
            {
                Id = "ProjectsGroups-1",
                Name = "Project Group",
                Slug = "project-group"
            },
            null);

        var environment = Node(
            "Environments-1",
            OctopusResourceKind.Environment,
            OctopusDocumentKind.Environment,
            "Production",
            new OctopusEnvironmentDto
            {
                Id = "Environments-1",
                Name = "Production",
                Slug = "production"
            },
            null);

        var lifecyclePhase = Node(
            "Lifecycles-1/phase/LifecyclePhases-1",
            OctopusResourceKind.LifecyclePhase,
            OctopusDocumentKind.Lifecycle,
            "Phase 1",
            new OctopusLifecyclePhaseDto
            {
                Id = "LifecyclePhases-1",
                Name = "Phase 1",
                MinimumEnvironmentsBeforePromotion = 1
            },
            "Lifecycles-1");

        var lifecycle = Node(
            "Lifecycles-1",
            OctopusResourceKind.Lifecycle,
            OctopusDocumentKind.Lifecycle,
            "Standard",
            new OctopusLifecycleDto
            {
                Id = "Lifecycles-1",
                Name = "Standard",
                Slug = "standard",
                Phases =
                [
                    new OctopusLifecyclePhaseDto
                    {
                        Id = "LifecyclePhases-1",
                        Name = "Phase 1",
                        MinimumEnvironmentsBeforePromotion = 1
                    }
                ]
            },
            null);

        var channel = Node(
            "Channels-1",
            OctopusResourceKind.Channel,
            OctopusDocumentKind.Channel,
            "Default",
            new OctopusChannelDto
            {
                Id = "Channels-1",
                Name = "Default",
                Slug = "default",
                ProjectId = "Projects-1",
                LifecycleId = "Lifecycles-1",
                IsDefault = true
            },
            "Projects-1");

        var project = Node(
            "Projects-1",
            OctopusResourceKind.Project,
            OctopusDocumentKind.Project,
            "App",
            new OctopusProjectDto
            {
                Id = "Projects-1",
                Name = "App",
                Slug = "app",
                VariableSetId = "VariableSets-1",
                DeploymentProcessId = "DeploymentProcesses-1",
                ProjectGroupId = "ProjectsGroups-1",
                LifecycleId = "Lifecycles-1"
            },
            null);

        var variableOne = Node(
            "Projects-1/variable/Variables-1",
            OctopusResourceKind.Variable,
            OctopusDocumentKind.VariableSet,
            "ApiKey",
            new OctopusVariableDto
            {
                Id = "Variables-1",
                Name = "ApiKey",
                Type = "String",
                Value = "secret-1"
            },
            "VariableSets-1");

        var variableTwo = Node(
            "Projects-1/variable/Variables-2",
            OctopusResourceKind.Variable,
            OctopusDocumentKind.VariableSet,
            "Region",
            new OctopusVariableDto
            {
                Id = "Variables-2",
                Name = "Region",
                Type = "String",
                Value = "ap-southeast-1"
            },
            "VariableSets-1");

        var variableSet = Node(
            "VariableSets-1",
            OctopusResourceKind.VariableSet,
            OctopusDocumentKind.VariableSet,
            "Variables",
            new OctopusVariableSetDto
            {
                Id = "VariableSets-1",
                OwnerId = "Projects-1",
                OwnerType = "Project",
                Variables =
                [
                    new OctopusVariableDto
                    {
                        Id = "Variables-1",
                        Name = "ApiKey",
                        Type = "String",
                        Value = "secret-1"
                    },
                    new OctopusVariableDto
                    {
                        Id = "Variables-2",
                        Name = "Region",
                        Type = "String",
                        Value = "ap-southeast-1"
                    }
                ]
            },
            "Projects-1");

        var deploymentAction = Node(
            "Projects-1/action/Actions-1",
            OctopusResourceKind.DeploymentAction,
            OctopusDocumentKind.DeploymentProcess,
            "Run",
            new OctopusDeploymentActionDto
            {
                Id = "Actions-1",
                Name = "Run",
                ActionType = "Octopus.Script",
                Packages =
                [
                    new OctopusActionPackageDto
                    {
                        Name = "app",
                        PackageId = "app",
                        FeedId = "77"
                    }
                ]
            },
            "Projects-1/step/Steps-1");

        var deploymentStep = Node(
            "Projects-1/step/Steps-1",
            OctopusResourceKind.DeploymentStep,
            OctopusDocumentKind.DeploymentProcess,
            "Deploy",
            new OctopusDeploymentStepDto
            {
                Id = "Steps-1",
                Name = "Deploy",
                Actions =
                [
                    new OctopusDeploymentActionDto
                    {
                        Id = "Actions-1",
                        Name = "Run",
                        ActionType = "Octopus.Script",
                        Packages =
                        [
                            new OctopusActionPackageDto
                            {
                                Name = "app",
                                PackageId = "app",
                                FeedId = "77"
                            }
                        ]
                    }
                ]
            },
            "DeploymentProcesses-1");

        var deploymentProcess = Node(
            "DeploymentProcesses-1",
            OctopusResourceKind.DeploymentProcess,
            OctopusDocumentKind.DeploymentProcess,
            "Process",
            new OctopusDeploymentProcessDto
            {
                Id = "DeploymentProcesses-1",
                OwnerId = "Projects-1",
                Steps =
                [
                    new OctopusDeploymentStepDto
                    {
                        Id = "Steps-1",
                        Name = "Deploy",
                        Actions =
                        [
                            new OctopusDeploymentActionDto
                            {
                                Id = "Actions-1",
                                Name = "Run",
                                ActionType = "Octopus.Script",
                                Packages =
                                [
                                    new OctopusActionPackageDto
                                    {
                                        Name = "app",
                                        PackageId = "app",
                                        FeedId = "77"
                                    }
                                ]
                            }
                        ]
                    }
                ]
            },
            "Projects-1");

        var release = Node(
            "Releases-1",
            OctopusResourceKind.Release,
            OctopusDocumentKind.Release,
            "1.0.0",
            new OctopusReleaseDto
            {
                Id = "Releases-1",
                Name = "1.0.0",
                ProjectId = "Projects-1",
                ChannelId = "Channels-1",
                Version = "1.0.0",
                Assembled = DateTimeOffset.Parse("2024-06-01T12:30:00Z"),
                ReleaseNotes = "Imported release notes",
                SelectedPackages =
                [
                    new OctopusSelectedPackageDto
                    {
                        ActionName = "Run",
                        PackageReferenceName = "app",
                        Version = "1.2.3"
                    }
                ]
            },
            "Projects-1");

        var ordered = new List<OctopusResourceNode>
        {
            projectGroup,
            environment,
            lifecycle,
            lifecyclePhase,
            project,
            channel,
            variableSet,
            variableOne,
            variableTwo,
            deploymentProcess,
            deploymentStep,
            deploymentAction,
            release
        };

        return new ScenarioNodes(
            sessionId,
            destinationSpaceId,
            projectGroup,
            environment,
            lifecycle,
            lifecyclePhase,
            project,
            channel,
            variableSet,
            variableOne,
            variableTwo,
            deploymentProcess,
            deploymentStep,
            deploymentAction,
            release,
            ordered,
            ordered,
            new ChannelUpdateCapture());
    }

    private static OctopusImportDependencyPlan BuildDependencyPlan(IReadOnlyList<OctopusResourceNode> orderedResources)
        => new(orderedResources, [], [], []);

    private static OctopusImportPreviewPlanDto BuildPreviewPlan(
        IReadOnlyList<OctopusResourceNode> orderedResources,
        IReadOnlyList<OctopusResourceNode> reusedResources = null)
    {
        reusedResources ??= [];

        return new OctopusImportPreviewPlanDto
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = orderedResources.Select(resource =>
            {
                var isReused = reusedResources.Any(r => string.Equals(r.SourceId, resource.SourceId, StringComparison.OrdinalIgnoreCase));
                return new OctopusImportResourceResultDto
                {
                    SourceId = resource.SourceId,
                    SourceType = resource.Kind.ToString(),
                    SourceName = resource.Name,
                    PreviewAction = isReused ? OctopusImportPreviewAction.ReuseExisting : OctopusImportPreviewAction.Create,
                    OutcomeState = isReused ? OctopusImportResourceOutcomeState.Reused : OctopusImportResourceOutcomeState.Pending,
                    DestinationId = isReused ? 200 : null
                };
            }).ToList()
        };
    }

    private static OctopusImportSessionResultDto BuildInitialResult(OctopusImportPreviewPlanDto previewPlan)
        => new()
        {
            Succeeded = false,
            Resources = previewPlan.Resources.Select(resource => new OctopusImportResourceResultDto
            {
                SourceId = resource.SourceId,
                SourceType = resource.SourceType,
                SourceName = resource.SourceName,
                PreviewAction = resource.PreviewAction,
                OutcomeState = resource.OutcomeState,
                DestinationId = resource.DestinationId,
                RequiredInputs = resource.RequiredInputs.Select(input => new OctopusImportRequiredInputDto
                {
                    InputKey = input.InputKey,
                    Kind = input.Kind,
                    SourceId = input.SourceId,
                    SourceType = input.SourceType,
                    Name = input.Name,
                    FieldName = input.FieldName,
                    ValueType = input.ValueType,
                    HasSourceValue = input.HasSourceValue,
                    IsRequired = input.IsRequired,
                    SourceScopes = input.SourceScopes.ToDictionary(pair => pair.Key, pair => pair.Value.ToList())
                }).ToList(),
                Diagnostics = resource.Diagnostics.Select(diagnostic => new OctopusImportDiagnosticDto
                {
                    Severity = diagnostic.Severity,
                    Code = diagnostic.Code,
                    Message = diagnostic.Message,
                    ResourceType = diagnostic.ResourceType,
                    SourceId = diagnostic.SourceId,
                    ResourceName = diagnostic.ResourceName
                }).ToList()
            }).ToList(),
            Diagnostics = previewPlan.Diagnostics.Select(diagnostic => new OctopusImportDiagnosticDto
            {
                Severity = diagnostic.Severity,
                Code = diagnostic.Code,
                Message = diagnostic.Message,
                ResourceType = diagnostic.ResourceType,
                SourceId = diagnostic.SourceId,
                ResourceName = diagnostic.ResourceName
            }).ToList()
        };

    private static OctopusResourceNode Node(
        string sourceId,
        OctopusResourceKind kind,
        OctopusDocumentKind documentKind,
        string name,
        object source,
        string parentSourceId)
        => new(
            sourceId,
            name,
            kind,
            documentKind,
            $"{sourceId}.json",
            "Projects-1",
            parentSourceId,
            false,
            source);

    private static Channel CloneChannel(Channel channel)
        => new()
        {
            Id = channel.Id,
            Name = channel.Name,
            Description = channel.Description,
            ProjectId = channel.ProjectId,
            LifecycleId = channel.LifecycleId,
            SpaceId = channel.SpaceId,
            Slug = channel.Slug,
            IsDefault = channel.IsDefault,
            CreatedDate = channel.CreatedDate,
            CreatedBy = channel.CreatedBy,
            LastModifiedDate = channel.LastModifiedDate,
            LastModifiedBy = channel.LastModifiedBy
        };

    private sealed record TestHarness(
        OctopusImportConfirmationOrchestrator Sut,
        TestOctopusImportSessionService SessionService,
        TestOctopusImportTransactionExecutor TransactionExecutor,
        Mock<IOctopusImportProjectMapper> ProjectMapper,
        Mock<IOctopusImportEnvironmentMapper> EnvironmentMapper,
        Mock<IOctopusImportLifecycleMapper> LifecycleMapper,
        Mock<IOctopusImportFeedMapper> FeedMapper,
        Mock<IOctopusImportVariableMapper> VariableMapper,
        Mock<IOctopusImportDeploymentProcessMapper> ProcessMapper,
        Mock<IOctopusImportExternalResourceShellMapper> ShellMapper,
        Mock<IOctopusImportDeploymentHistoryImporter> DeploymentHistoryImporter,
        Mock<IMediator> Mediator,
        Mock<IProjectDataProvider> ProjectDataProvider,
        Mock<IChannelDataProvider> ChannelDataProvider,
        Mock<IOctopusImportPreviewValidator> PreviewValidator,
        Mock<ITeamService> TeamService,
        ScenarioNodes Nodes,
        OctopusImportDependencyPlan DependencyPlan,
        OctopusImportPreviewPlanDto PreviewPlan,
        OctopusImportConfirmationRequest Request);

    private sealed record ChannelUpdateCapture
    {
        public Channel Captured { get; set; }
    }

    private sealed record ScenarioNodes(
        Guid SessionId,
        int DestinationSpaceId,
        OctopusResourceNode ProjectGroup,
        OctopusResourceNode Environment,
        OctopusResourceNode Lifecycle,
        OctopusResourceNode LifecyclePhase,
        OctopusResourceNode Project,
        OctopusResourceNode Channel,
        OctopusResourceNode VariableSet,
        OctopusResourceNode VariableOne,
        OctopusResourceNode VariableTwo,
        OctopusResourceNode DeploymentProcess,
        OctopusResourceNode DeploymentStep,
        OctopusResourceNode DeploymentAction,
        OctopusResourceNode Release,
        IReadOnlyList<OctopusResourceNode> MinimalOrderedResources,
        IReadOnlyList<OctopusResourceNode> RichOrderedResources,
        ChannelUpdateCapture ChannelUpdate);

    // The rows the set's save wrote, as confirmation reads them back to record each variable's row.
    private static Mock<IOctopusImportDestinationDataProvider> VariableRowsOf(ScenarioNodes nodes)
    {
        var destination = new Mock<IOctopusImportDestinationDataProvider>();
        var rows = nodes.VariableSet == null ? new List<OctopusImportDestinationChild>() : [new(nameof(OctopusResourceKind.Variable), 1002, nodes.VariableOne.Name) { Id = 1004, Scopes = [] }, new(nameof(OctopusResourceKind.Variable), 1002, nodes.VariableTwo.Name) { Id = 1005, Scopes = [] }];

        destination.Setup(d => d.GetChildNamesAsync(It.IsAny<int>(), OctopusResourceKind.Variable, It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync((int _, OctopusResourceKind _, IReadOnlyCollection<int> ownerIds, CancellationToken _) => rows.Where(r => ownerIds.Contains(r.OwnerId)).ToList());

        return destination;
    }

    private sealed class TestOctopusImportSessionService : IOctopusImportSessionService
    {
        public TestOctopusImportSessionService(
            Guid sessionId,
            int destinationSpaceId,
            OctopusImportPreviewPlanDto previewPlan)
        {
            CurrentSession = new OctopusImportSessionDto
            {
                SessionId = sessionId,
                DestinationSpaceId = destinationSpaceId,
                OwnerUserId = 42,
                State = OctopusImportSessionState.Validated,
                Result = BuildInitialResult(previewPlan),
                ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
                LastStateChangedAt = DateTimeOffset.UtcNow
            };
        }

        public OctopusImportSessionDto CurrentSession { get; private set; }

        public OctopusImportSessionResultDto RecordedResult { get; private set; }

        public int GetSessionCalls { get; private set; }

        public int TryStartConfirmationCalls { get; private set; }

        public byte[] ExpectedDataVersion { get; private set; }

        public int RecordResultCalls { get; private set; }

        public bool AdmissionShouldSucceed { get; set; } = true;

        public Task<OctopusImportSessionDto> CreateSessionAsync(int destinationSpaceId, OctopusImportSourceSummaryDto sourceSummary, DateTimeOffset expiresAt, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> CreateSessionAsync(int destinationSpaceId, OctopusImportSourceSummaryDto sourceSummary, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> RegisterTemporaryUploadAsync(Guid sessionId, int destinationSpaceId, OctopusImportTemporaryUpload temporaryUpload, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> RegisterTemporaryUploadAsync(Guid sessionId, int destinationSpaceId, OctopusImportTemporaryUpload temporaryUpload, OctopusImportSourceSummaryDto sourceSummary, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> UpdatePayloadAndTransitionAsync(Guid sessionId, int destinationSpaceId, OctopusImportSessionState expectedState, OctopusImportSessionState newState, string redactedNormalizedDataJson = null, string validatedPlanJson = null, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> ReplaceValidatedPlanAsync(Guid sessionId, int destinationSpaceId, string validatedPlanJson, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<int> ExpireSessionsAsync(DateTimeOffset now, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<IReadOnlyList<OctopusImportResumableSessionDto>> ListResumableSessionsAsync(int destinationSpaceId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> UpdateHistoryFetchAsync(Guid sessionId, int destinationSpaceId, OctopusImportHistoryFetchDto historyFetch, Guid? expectedChunkId, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> UpdateProjectSelectionAsync(Guid sessionId, int destinationSpaceId, List<string> projectIds, byte[] expectedDataVersion, CancellationToken ct = default)
            => throw new NotSupportedException();

        public Task<OctopusImportSessionDto> GetSessionAsync(Guid sessionId, int destinationSpaceId, CancellationToken ct = default)
        {
            GetSessionCalls++;
            return Task.FromResult(CloneSession(CurrentSession));
        }

        public Task<bool> TryStartConfirmationAsync(Guid sessionId, int destinationSpaceId, byte[] expectedDataVersion = null, CancellationToken ct = default)
        {
            TryStartConfirmationCalls++;
            ExpectedDataVersion = expectedDataVersion;

            if (CurrentSession.State != OctopusImportSessionState.Validated)
                return Task.FromResult(false);

            if (AdmissionShouldSucceed)
            {
                CurrentSession.State = OctopusImportSessionState.Importing;
                CurrentSession.LastStateChangedAt = DateTimeOffset.UtcNow;
                return Task.FromResult(true);
            }

            CurrentSession.State = OctopusImportSessionState.Importing;
            CurrentSession.LastStateChangedAt = DateTimeOffset.UtcNow;
            return Task.FromResult(false);
        }

        public Guid? AttemptId { get; private set; }

        public int ReturnToValidatedCalls { get; private set; }

        public OctopusImportConfirmationFailureDto ReturnedFailure { get; private set; }

        /// <summary>Overrides what <see cref="IsConfirmationHeldAsync"/> answers (null = the real answer).</summary>
        public bool? HeldOverride { get; set; }

        public Task<bool> TryStartConfirmationAsync(Guid sessionId, int destinationSpaceId, Guid attemptId, byte[] expectedDataVersion, CancellationToken ct = default)
        {
            AttemptId = attemptId;

            return TryStartConfirmationAsync(sessionId, destinationSpaceId, expectedDataVersion, ct);
        }

        public Task<bool> IsConfirmationHeldAsync(Guid sessionId, Guid attemptId, CancellationToken ct = default) => Task.FromResult(HeldOverride ?? IsHeldBy(attemptId));

        public Task<OctopusImportSessionDto> SettleConfirmationAsync(Guid sessionId, int destinationSpaceId, Guid attemptId, OctopusImportSessionState terminalState, OctopusImportSessionResultDto result, CancellationToken ct = default)
        {
            if (!IsHeldBy(attemptId))
                throw new OctopusImportConfirmationFencedException(sessionId, attemptId);

            return RecordResultAsync(sessionId, destinationSpaceId, terminalState, result, ct);
        }

        public Task<OctopusImportSessionDto> ReturnConfirmationToValidatedAsync(Guid sessionId, int destinationSpaceId, OctopusImportConfirmationFailureDto failure, CancellationToken ct = default)
        {
            ReturnToValidatedCalls++;

            if (IsHeldBy(failure.AttemptId))
            {
                ReturnedFailure = failure;
                CurrentSession.State = OctopusImportSessionState.Validated;
                CurrentSession.LastConfirmationFailure = failure;
                AttemptId = null;
            }

            return Task.FromResult(CloneSession(CurrentSession));
        }

        public Task<OctopusImportSessionDto> RecordConfirmationNotStartedAsync(Guid sessionId, int destinationSpaceId, OctopusImportConfirmationFailureDto failure, CancellationToken ct = default)
        {
            CurrentSession.LastConfirmationFailure = failure;

            return Task.FromResult(CloneSession(CurrentSession));
        }

        /// <summary>Moves the session on behind the running attempt's back (the recovery sweep, or a commit that landed after all).</summary>
        public void MoveOn(OctopusImportSessionState state)
        {
            CurrentSession.State = state;
            AttemptId = null;
        }

        public SessionSnapshot Capture() => new(CurrentSession.State, CloneResult(CurrentSession.Result), CurrentSession.CompletedAt, AttemptId);

        public void Restore(SessionSnapshot snapshot)
        {
            CurrentSession.State = snapshot.State;
            CurrentSession.Result = snapshot.Result;
            CurrentSession.CompletedAt = snapshot.CompletedAt;
            AttemptId = snapshot.AttemptId;
        }

        private bool IsHeldBy(Guid attemptId) => CurrentSession.State == OctopusImportSessionState.Importing && AttemptId == attemptId;

        public Task<OctopusImportSessionDto> RecordResultAsync(Guid sessionId, int destinationSpaceId, OctopusImportSessionState terminalState, OctopusImportSessionResultDto result, CancellationToken ct = default)
        {
            RecordResultCalls++;

            RecordedResult = CloneResult(result);
            RecordedResult.Succeeded = terminalState == OctopusImportSessionState.Succeeded;
            RecordedResult.CompletedAt = DateTimeOffset.UtcNow;

            CurrentSession.State = terminalState;
            CurrentSession.Result = CloneResult(RecordedResult);
            CurrentSession.CompletedAt = RecordedResult.CompletedAt;
            CurrentSession.LastStateChangedAt = RecordedResult.CompletedAt;

            return Task.FromResult(CloneSession(CurrentSession));
        }

        private static OctopusImportSessionDto CloneSession(OctopusImportSessionDto session)
            => session == null
                ? null
                : new OctopusImportSessionDto
                {
                    SessionId = session.SessionId,
                    DestinationSpaceId = session.DestinationSpaceId,
                    OwnerUserId = session.OwnerUserId,
                    State = session.State,
                    SourceSummary = session.SourceSummary,
                    Result = CloneResult(session.Result),
                    ExpiresAt = session.ExpiresAt,
                    CompletedAt = session.CompletedAt,
                    LastStateChangedAt = session.LastStateChangedAt,
                    LastConfirmationFailure = session.LastConfirmationFailure
                };

        private static OctopusImportSessionResultDto CloneResult(OctopusImportSessionResultDto result)
            => result == null
                ? null
                : new OctopusImportSessionResultDto
                {
                    Succeeded = result.Succeeded,
                    CompletedAt = result.CompletedAt,
                    Resources = result.Resources.Select(CloneResource).ToList(),
                    IdMappings = result.IdMappings.Select(CloneMapping).ToList(),
                    Diagnostics = result.Diagnostics.Select(CloneDiagnostic).ToList(),
                    MissingSensitiveValues = result.MissingSensitiveValues.ToList()
                };

        private static OctopusImportResourceResultDto CloneResource(OctopusImportResourceResultDto resource)
            => resource == null
                ? null
                : new OctopusImportResourceResultDto
                {
                    SourceId = resource.SourceId,
                    SourceType = resource.SourceType,
                    SourceName = resource.SourceName,
                    PreviewAction = resource.PreviewAction,
                    OutcomeState = resource.OutcomeState,
                    DestinationId = resource.DestinationId,
                    RequiredInputs = resource.RequiredInputs.Select(CloneRequiredInput).ToList(),
                    Diagnostics = resource.Diagnostics.Select(CloneDiagnostic).ToList()
                };

        private static OctopusImportRequiredInputDto CloneRequiredInput(OctopusImportRequiredInputDto input)
            => input == null
                ? null
                : new OctopusImportRequiredInputDto
                {
                    InputKey = input.InputKey,
                    Kind = input.Kind,
                    SourceId = input.SourceId,
                    SourceType = input.SourceType,
                    Name = input.Name,
                    FieldName = input.FieldName,
                    ValueType = input.ValueType,
                    HasSourceValue = input.HasSourceValue,
                    IsRequired = input.IsRequired,
                    SourceScopes = input.SourceScopes.ToDictionary(pair => pair.Key, pair => pair.Value.ToList())
                };

        private static OctopusImportIdMappingDto CloneMapping(OctopusImportIdMappingDto mapping)
            => mapping == null
                ? null
                : new OctopusImportIdMappingDto
                {
                    SourceId = mapping.SourceId,
                    SourceType = mapping.SourceType,
                    SourceName = mapping.SourceName,
                    DestinationType = mapping.DestinationType,
                    DestinationId = mapping.DestinationId,
                    OutcomeState = mapping.OutcomeState
                };

        private static OctopusImportDiagnosticDto CloneDiagnostic(OctopusImportDiagnosticDto diagnostic)
            => diagnostic == null
                ? null
                : new OctopusImportDiagnosticDto
                {
                    Severity = diagnostic.Severity,
                    Code = diagnostic.Code,
                    Message = diagnostic.Message,
                    ResourceType = diagnostic.ResourceType,
                    SourceId = diagnostic.SourceId,
                    ResourceName = diagnostic.ResourceName
                };
    }

    /// <summary>Fires every timer at once (on the thread pool) and records what it was asked to wait, so a retry's backoff costs no test time.</summary>
    private sealed class ImmediateTime : TimeProvider
    {
        public List<TimeSpan> Waits { get; } = [];

        public override ITimer CreateTimer(TimerCallback callback, object state, TimeSpan dueTime, TimeSpan period)
        {
            Waits.Add(dueTime);
            ThreadPool.QueueUserWorkItem(_ => callback(state));

            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed record SessionSnapshot(OctopusImportSessionState State, OctopusImportSessionResultDto Result, DateTimeOffset? CompletedAt, Guid? AttemptId);

    private sealed class TestOctopusImportTransactionExecutor : IOctopusImportTransactionExecutor
    {
        public int ExecuteCalls { get; private set; }

        public bool ThrowAfterAction { get; set; }

        public bool UseGate { get; set; }

        public TaskCompletionSource<bool> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task ExecuteInImportTransactionAsync(OctopusImportTransactionContext context, Func<OctopusImportTransactionContext, CancellationToken, Task> action, CancellationToken ct = default)
        {
            await ExecuteInImportTransactionAsync(context, async (tx, token) =>
            {
                await action(tx, token).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }

        public async Task<T> ExecuteInImportTransactionAsync<T>(OctopusImportTransactionContext context, Func<OctopusImportTransactionContext, CancellationToken, Task<T>> action, CancellationToken ct = default)
        {
            ExecuteCalls++;
            Entered.TrySetResult(true);

            if (UseGate)
                await Release.Task.ConfigureAwait(false);

            Contexts.Add(context);

            var before = Sessions?.Capture();

            try
            {
                var result = await action(context, ct).ConfigureAwait(false);

                if (Failures.TryDequeue(out var failure)) throw failure;
                if (ThrowAfterAction)
                    throw AfterActionException;

                return result;
            }
            catch when (before != null)
            {
                Sessions.Restore(before);
                throw;
            }
        }

        /// <summary>The session service whose writes inside the transaction roll back with it, as the real session row would.</summary>
        public TestOctopusImportSessionService Sessions { get; set; }

        /// <summary>Thrown, one per attempt, after the attempt's work and before its commit.</summary>
        public Queue<Exception> Failures { get; } = new();

        public Exception AfterActionException { get; set; } = new InvalidOperationException("boom");

        public List<OctopusImportTransactionContext> Contexts { get; } = [];
    }
}
