using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Mediator.Net.Contracts;
using Squid.Core.Handlers.CommandHandlers.OctopusImport;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.Secrets;
using Squid.Message.Commands.OctopusImport;
using Squid.Message.Enums;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;

using Squid.UnitTests.Services.OctopusImport.SessionFiles;

namespace Squid.UnitTests.Handlers.OctopusImport;

public class ConfirmOctopusImportCommandHandlerTests
{
    [Fact]
    public async Task Handle_WhenSessionIsValidated_ConfirmsAndReturnsSucceededSession()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        var uploadPath = CreateTempFile();
        var preview = Preview();
        preview.Resources.Single().SourceType = "Unknown";
        var validatedPlan = new OctopusImportValidatedPlanDto
        {
            PreviewPlan = preview,
            Validation = new OctopusImportValidationResultDto()
        };

        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, uploadPath, OctopusImportSessionState.Validated, validatedPlan));
        harness.PlanningPipeline
            .Setup(p => p.BuildPreviewAsync(uploadPath, 7, It.IsAny<OctopusImportChoiceSelections>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(preview));
        harness.ConfirmationOrchestrator
            .Setup(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctopusImportSessionDto
            {
                SessionId = sessionId,
                DestinationSpaceId = 7,
                State = OctopusImportSessionState.Succeeded,
                Result = new OctopusImportSessionResultDto
                {
                    Succeeded = true
                }
            });

        var response = await harness.Sut.Handle(Context(new ConfirmOctopusImportCommand
        {
            SessionId = sessionId,
            SpaceId = 7
        }), CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.OK);
        response.Data.Session.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.ConfirmationOrchestrator.Verify(o => o.ConfirmAsync(
            It.Is<OctopusImportConfirmationRequest>(request =>
                request.SessionId == sessionId &&
                request.DestinationSpaceId == 7 &&
                request.PreviewPlan.Resources.Single().SourceId == "Projects-1"),
            It.IsAny<CancellationToken>()), Times.Once);
        harness.AuthorizationService.Verify(a => a.EnsurePermissionAsync(
            It.Is<PermissionCheckRequest>(request =>
                request.UserId == 42
                && request.SpaceId == 7
                && request.Permission == Permission.ProjectCreate
                && !request.ActsOnEveryProject),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(OctopusResourceKind.ProjectGroup, OctopusImportPreviewAction.Create, Permission.ProjectCreate, false)]
    [InlineData(OctopusResourceKind.Project, OctopusImportPreviewAction.Create, Permission.ProjectCreate, false)]
    [InlineData(OctopusResourceKind.Environment, OctopusImportPreviewAction.Create, Permission.EnvironmentCreate, false)]
    [InlineData(OctopusResourceKind.Lifecycle, OctopusImportPreviewAction.Create, Permission.LifecycleCreate, false)]
    [InlineData(OctopusResourceKind.Feed, OctopusImportPreviewAction.Create, Permission.FeedEdit, false)]
    [InlineData(OctopusResourceKind.Account, OctopusImportPreviewAction.Create, Permission.AccountCreate, false)]
    [InlineData(OctopusResourceKind.Channel, OctopusImportPreviewAction.Create, Permission.ChannelCreate, false)]
    [InlineData(OctopusResourceKind.Channel, OctopusImportPreviewAction.Create, Permission.ChannelEdit, true)]
    [InlineData(OctopusResourceKind.VariableSet, OctopusImportPreviewAction.Create, Permission.VariableEdit, false)]
    [InlineData(OctopusResourceKind.DeploymentProcess, OctopusImportPreviewAction.Create, Permission.ProcessEdit, false)]
    [InlineData(OctopusResourceKind.Release, OctopusImportPreviewAction.Create, Permission.ReleaseCreate, false)]
    [InlineData(OctopusResourceKind.Team, OctopusImportPreviewAction.Create, Permission.TeamCreate, false)]
    [InlineData(OctopusResourceKind.LibraryVariableSet, OctopusImportPreviewAction.Create, Permission.VariableEdit, false)]
    [InlineData(OctopusResourceKind.Deployment, OctopusImportPreviewAction.Create, Permission.DeploymentCreate, false)]
    [InlineData(OctopusResourceKind.ServerTask, OctopusImportPreviewAction.Create, Permission.DeploymentCreate, false)]
    [InlineData(OctopusResourceKind.Release, OctopusImportPreviewAction.Update, Permission.ReleaseEdit, false)]           // rewrites an imported release's notes
    [InlineData(OctopusResourceKind.Deployment, OctopusImportPreviewAction.Update, Permission.DeploymentCreate, false)]  // rewrites an imported history unit
    [InlineData(OctopusResourceKind.ServerTask, OctopusImportPreviewAction.Update, Permission.DeploymentCreate, false)]
    public async Task Handle_WhenPlanWritesResource_PreflightsMappedPermission(OctopusResourceKind resourceKind, OctopusImportPreviewAction action, Permission expectedPermission, bool isDefaultChannel)
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        var uploadPath = CreateTempFile();
        var sourceId = $"{resourceKind}-1";
        var preview = Preview(sourceId, resourceKind.ToString(), action);
        var validatedPlan = new OctopusImportValidatedPlanDto
        {
            PreviewPlan = preview,
            Validation = new OctopusImportValidationResultDto()
        };

        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, uploadPath, OctopusImportSessionState.Validated, validatedPlan));
        harness.PlanningPipeline
            .Setup(p => p.BuildPreviewAsync(uploadPath, 7, It.IsAny<OctopusImportChoiceSelections>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Snapshot(preview, resourceKind, sourceId, isDefaultChannel));
        harness.ConfirmationOrchestrator
            .Setup(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctopusImportSessionDto
            {
                SessionId = sessionId,
                DestinationSpaceId = 7,
                State = OctopusImportSessionState.Succeeded
            });

        await harness.Sut.Handle(Context(new ConfirmOctopusImportCommand
        {
            SessionId = sessionId,
            SpaceId = 7
        }), CancellationToken.None);

        harness.AuthorizationService.Verify(a => a.EnsurePermissionAsync(
            It.Is<PermissionCheckRequest>(request =>
                request.UserId == 42
                && request.SpaceId == 7
                && request.Permission == expectedPermission
                && !request.ActsOnEveryProject),
            It.IsAny<CancellationToken>()), Times.Once);
        harness.ResourcePermissionChecks.ShouldBe(1);
    }

    [Theory]
    [InlineData(OctopusResourceKind.Release, OctopusImportPreviewAction.AlreadyImported)]
    [InlineData(OctopusResourceKind.Release, OctopusImportPreviewAction.ReuseExisting)]
    [InlineData(OctopusResourceKind.Deployment, OctopusImportPreviewAction.AlreadyImported)]
    [InlineData(OctopusResourceKind.ServerTask, OctopusImportPreviewAction.Skip)]
    public async Task Handle_WhenPlanWritesNothing_PreflightsNoResourcePermission(OctopusResourceKind resourceKind, OctopusImportPreviewAction action)
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        var uploadPath = CreateTempFile();
        var sourceId = $"{resourceKind}-1";
        var preview = Preview(sourceId, resourceKind.ToString(), action);
        var validatedPlan = new OctopusImportValidatedPlanDto { PreviewPlan = preview, Validation = new OctopusImportValidationResultDto() };

        harness.SessionDataProvider.Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>())).ReturnsAsync(Session(sessionId, uploadPath, OctopusImportSessionState.Validated, validatedPlan));
        harness.PlanningPipeline.Setup(p => p.BuildPreviewAsync(uploadPath, 7, It.IsAny<OctopusImportChoiceSelections>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(preview, resourceKind, sourceId, false));
        harness.ConfirmationOrchestrator.Setup(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new OctopusImportSessionDto { SessionId = sessionId, DestinationSpaceId = 7, State = OctopusImportSessionState.Succeeded });

        await harness.Sut.Handle(Context(new ConfirmOctopusImportCommand { SessionId = sessionId, SpaceId = 7 }), CancellationToken.None);

        harness.ResourcePermissionChecks.ShouldBe(0);
    }

    [Fact]
    public async Task Handle_WhenSessionIsAlreadyTerminal_ReturnsCurrentSessionWithoutConfirmingAgain()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();

        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, CreateTempFile(), OctopusImportSessionState.Succeeded));
        harness.SessionService
            .Setup(s => s.GetSessionAsync(sessionId, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctopusImportSessionDto
            {
                SessionId = sessionId,
                DestinationSpaceId = 7,
                State = OctopusImportSessionState.Succeeded
            });

        var response = await harness.Sut.Handle(Context(new ConfirmOctopusImportCommand
        {
            SessionId = sessionId,
            SpaceId = 7
        }), CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.OK);
        response.Data.Session.State.ShouldBe(OctopusImportSessionState.Succeeded);
        harness.ConfirmationOrchestrator.Verify(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Handle_WhenOwnedSessionHasNoTemporaryUpload_ReturnsBadRequestWithoutConfirming()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();

        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, null, OctopusImportSessionState.Validated));

        var response = await harness.Sut.Handle(Context(new ConfirmOctopusImportCommand
        {
            SessionId = sessionId,
            SpaceId = 7
        }), CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.BadRequest);
        response.Data.Session.State.ShouldBe(OctopusImportSessionState.Validated);
        harness.PlanningPipeline.Verify(
            p => p.BuildPreviewAsync(
                It.IsAny<string>(),
                It.IsAny<int>(),
                It.IsAny<OctopusImportChoiceSelections>(),
                It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
        harness.ConfirmationOrchestrator.Verify(
            o => o.ConfirmAsync(
                It.IsAny<OctopusImportConfirmationRequest>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task Handle_LoadsTheSessionExportSecretsBeforePlanningAndConfirming()
    {
        var harness = new Harness();
        var secretStore = new Mock<IOctopusImportExportSecretStore>();
        var accessor = new OctopusExportSecretsAccessor();
        var sut = harness.CreateSut(secretStore.Object, accessor);
        var sessionId = Guid.NewGuid();
        var uploadPath = CreateTempFile();
        var preview = Preview();
        var secretsAvailableWhenPlanning = false;
        var secretsAvailableWhenConfirming = false;

        secretStore.Setup(s => s.LoadAsync(sessionId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(OctopusExportSecrets.FromPassword("pw"));
        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, uploadPath, OctopusImportSessionState.Validated, new OctopusImportValidatedPlanDto { PreviewPlan = preview, Validation = new OctopusImportValidationResultDto() }));
        harness.PlanningPipeline
            .Setup(p => p.BuildPreviewAsync(uploadPath, 7, It.IsAny<OctopusImportChoiceSelections>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .Callback(() => secretsAvailableWhenPlanning = accessor.Secrets.IsAvailable)
            .ReturnsAsync(Snapshot(preview));
        harness.ConfirmationOrchestrator
            .Setup(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => secretsAvailableWhenConfirming = accessor.Secrets.IsAvailable)
            .ReturnsAsync(new OctopusImportSessionDto { SessionId = sessionId, DestinationSpaceId = 7, State = OctopusImportSessionState.Succeeded });

        await sut.Handle(Context(new ConfirmOctopusImportCommand { SessionId = sessionId, SpaceId = 7 }), CancellationToken.None);

        secretsAvailableWhenPlanning.ShouldBeTrue();
        secretsAvailableWhenConfirming.ShouldBeTrue();
        secretStore.Verify(s => s.LoadAsync(sessionId, 7, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("unreadable", false)]
    [InlineData("none", true)]
    [InlineData("notretained", true)]
    public async Task Handle_RetainedExportPasswordUnreadable_RefusesWithoutStartingConfirmation_SoTheSessionStaysRecoverable(string secretsState, bool expectConfirmation)
    {
        // The plan was validated WITH the decrypted secrets; confirming without them would silently import a
        // different result and end the session terminally. Refusing keeps it Validated: restoring the master
        // key and retrying works, otherwise the session expires (which clears the password).
        // A password that was never retained (no at-rest key at upload) can never become readable and the plan
        // was validated without it, so it confirms exactly like a session without a password.
        var harness = new Harness();
        var secretStore = new Mock<IOctopusImportExportSecretStore>();
        var sut = harness.CreateSut(secretStore.Object, new OctopusExportSecretsAccessor());
        var sessionId = Guid.NewGuid();
        var uploadPath = CreateTempFile();
        var preview = Preview();

        secretStore.Setup(s => s.LoadAsync(sessionId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(secretsState switch { "unreadable" => OctopusExportSecrets.Unreadable, "notretained" => OctopusExportSecrets.NotRetained, _ => OctopusExportSecrets.None });
        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, uploadPath, OctopusImportSessionState.Validated, new OctopusImportValidatedPlanDto { PreviewPlan = preview, Validation = new OctopusImportValidationResultDto() }));
        harness.PlanningPipeline.Setup(p => p.BuildPreviewAsync(uploadPath, 7, It.IsAny<OctopusImportChoiceSelections>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(preview));
        harness.ConfirmationOrchestrator
            .Setup(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctopusImportSessionDto { SessionId = sessionId, DestinationSpaceId = 7, State = OctopusImportSessionState.Succeeded });

        var response = await sut.Handle(Context(new ConfirmOctopusImportCommand { SessionId = sessionId, SpaceId = 7 }), CancellationToken.None);

        response.Code.ShouldBe(expectConfirmation ? HttpStatusCode.OK : HttpStatusCode.BadRequest);
        harness.ConfirmationOrchestrator.Verify(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()), expectConfirmation ? Times.Once() : Times.Never());

        if (expectConfirmation) return;

        response.Data.Session.State.ShouldBe(OctopusImportSessionState.Validated);
        response.Data.BlockerSummary.BlockingReasons.Select(r => r.Code).ShouldBe([OctopusImportPreviewDiagnosticCodes.ExportPasswordUnavailable]);
    }

    [Theory]
    [InlineData(true)]   // background: queued as the owner, the session is returned still Validated
    [InlineData(false)]  // default: confirmed inline, exactly as before the flag existed
    public async Task Confirm_RunInBackground_EnqueuesRunner_ReturnsValidated_OtherwiseRunsSynchronously(bool runInBackground)
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();
        var uploadPath = CreateTempFile();
        var preview = Preview();
        Expression<Func<IOctopusImportConfirmationJob, Task>> queued = null;

        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, uploadPath, OctopusImportSessionState.Validated, new OctopusImportValidatedPlanDto { PreviewPlan = preview, Validation = new OctopusImportValidationResultDto() }));
        harness.SessionService.Setup(s => s.GetSessionAsync(sessionId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(new OctopusImportSessionDto { SessionId = sessionId, DestinationSpaceId = 7, State = OctopusImportSessionState.Validated });
        harness.PlanningPipeline.Setup(p => p.BuildPreviewAsync(uploadPath, 7, It.IsAny<OctopusImportChoiceSelections>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>())).ReturnsAsync(Snapshot(preview));
        harness.ConfirmationOrchestrator
            .Setup(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OctopusImportSessionDto { SessionId = sessionId, DestinationSpaceId = 7, State = OctopusImportSessionState.Succeeded });
        harness.BackgroundJobClient
            .Setup(c => c.Enqueue(It.IsAny<Expression<Func<IOctopusImportConfirmationJob, Task>>>(), It.IsAny<string>()))
            .Callback<Expression<Func<IOctopusImportConfirmationJob, Task>>, string>((call, _) => queued = call)
            .Returns("job-1");

        var response = await harness.Sut.Handle(Context(new ConfirmOctopusImportCommand { SessionId = sessionId, SpaceId = 7, RunInBackground = runInBackground }), CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.OK);
        response.Data.Session.State.ShouldBe(runInBackground ? OctopusImportSessionState.Validated : OctopusImportSessionState.Succeeded);
        harness.ConfirmationOrchestrator.Verify(o => o.ConfirmAsync(It.IsAny<OctopusImportConfirmationRequest>(), It.IsAny<CancellationToken>()), runInBackground ? Times.Never() : Times.Once());
        harness.PlanningPipeline.Verify(p => p.BuildPreviewAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<OctopusImportChoiceSelections>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()), runInBackground ? Times.Never() : Times.Once());
        harness.BackgroundJobClient.Verify(c => c.Enqueue(It.IsAny<Expression<Func<IOctopusImportConfirmationJob, Task>>>(), It.IsAny<string>()), runInBackground ? Times.Once() : Times.Never());

        if (!runInBackground) return;

        var job = new Mock<IOctopusImportConfirmationJob>();
        await queued.Compile()(job.Object);
        job.Verify(j => j.RunAsOwnerAsync(sessionId, 7, 42, It.IsAny<byte[]>(), CancellationToken.None), Times.Once);
    }

    [Theory]
    [InlineData("no-upload")]
    [InlineData("no-plan")]
    [InlineData("password-unreadable")]
    [InlineData("not-validated")]
    public async Task Confirm_RunInBackground_SessionThatCannotBeConfirmed_RefusedAtOnce_NothingQueued(string defect)
    {
        var harness = new Harness();
        var secretStore = new Mock<IOctopusImportExportSecretStore>();
        var sut = harness.CreateSut(secretStore.Object, new OctopusExportSecretsAccessor());
        var sessionId = Guid.NewGuid();
        var plan = defect == "no-plan" ? null : new OctopusImportValidatedPlanDto { PreviewPlan = Preview(), Validation = new OctopusImportValidationResultDto() };
        var state = defect == "not-validated" ? OctopusImportSessionState.Previewed : OctopusImportSessionState.Validated;

        secretStore.Setup(s => s.LoadAsync(sessionId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(defect == "password-unreadable" ? OctopusExportSecrets.Unreadable : OctopusExportSecrets.None);
        harness.SessionDataProvider
            .Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Session(sessionId, defect == "no-upload" ? null : CreateTempFile(), state, plan));

        var response = await sut.Handle(Context(new ConfirmOctopusImportCommand { SessionId = sessionId, SpaceId = 7, RunInBackground = true }), CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.BadRequest);
        response.Data.Session.State.ShouldBe(state);
        response.Data.BlockerSummary.BlockingReasons.Count.ShouldBe(1);
        harness.BackgroundJobClient.Verify(c => c.Enqueue(It.IsAny<Expression<Func<IOctopusImportConfirmationJob, Task>>>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task Confirm_RunInBackground_SessionAlreadyImporting_ReturnsItWithoutQueueingAgain()
    {
        var harness = new Harness();
        var sessionId = Guid.NewGuid();

        harness.SessionDataProvider.Setup(p => p.GetSessionNoTrackingAsync(sessionId, 42, 7, It.IsAny<CancellationToken>())).ReturnsAsync(Session(sessionId, CreateTempFile(), OctopusImportSessionState.Importing));
        harness.SessionService.Setup(s => s.GetSessionAsync(sessionId, 7, It.IsAny<CancellationToken>())).ReturnsAsync(new OctopusImportSessionDto { SessionId = sessionId, DestinationSpaceId = 7, State = OctopusImportSessionState.Importing });

        var response = await harness.Sut.Handle(Context(new ConfirmOctopusImportCommand { SessionId = sessionId, SpaceId = 7, RunInBackground = true }), CancellationToken.None);

        response.Code.ShouldBe(HttpStatusCode.OK);
        response.Data.Session.State.ShouldBe(OctopusImportSessionState.Importing);
        harness.BackgroundJobClient.Verify(c => c.Enqueue(It.IsAny<Expression<Func<IOctopusImportConfirmationJob, Task>>>(), It.IsAny<string>()), Times.Never);
    }

    private static OctopusImportPreviewPlanDto Preview(string sourceId = "Projects-1", string sourceType = "Project", OctopusImportPreviewAction action = OctopusImportPreviewAction.Create)
        => new()
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources =
            [
                new OctopusImportResourceResultDto
                {
                    SourceId = sourceId,
                    SourceType = sourceType,
                    SourceName = "Project",
                    PreviewAction = action,
                    OutcomeState = OctopusImportResourceOutcomeState.Pending
                }
            ]
        };

    private static OctopusImportPlanningSnapshot Snapshot(OctopusImportPreviewPlanDto preview)
        => new(
            new OctopusResourceGraph(
            [
                new OctopusResourceNode(
                    "Projects-1",
                    "Project",
                    OctopusResourceKind.Project,
                    OctopusDocumentKind.Project,
                    "project.json",
                    null,
                    null,
                    false,
                    new object())
            ],
            [],
            [],
            []),
            new OctopusImportDependencyPlan([], [], [], []),
            new OctopusImportConflictDiscoveryResult([]),
            preview);

    private static OctopusImportPlanningSnapshot Snapshot(
        OctopusImportPreviewPlanDto preview,
        OctopusResourceKind resourceKind,
        string sourceId,
        bool isDefaultChannel)
        => new(
            new OctopusResourceGraph(
            [
                new OctopusResourceNode(
                    sourceId,
                    resourceKind.ToString(),
                    resourceKind,
                    OctopusDocumentKind.Unknown,
                    "resource.json",
                    null,
                    null,
                    false,
                    resourceKind == OctopusResourceKind.Channel
                        ? new OctopusChannelDto { IsDefault = isDefaultChannel }
                        : new object())
            ],
            [],
            [],
            []),
            new OctopusImportDependencyPlan([], [], [], []),
            new OctopusImportConflictDiscoveryResult([]),
            preview);

    private static string CreateTempFile()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        File.WriteAllText(path, "{}");
        return path;
    }

    private static OctopusImportSession Session(
        Guid sessionId,
        string uploadPath,
        OctopusImportSessionState state,
        OctopusImportValidatedPlanDto validatedPlan = null)
        => new()
        {
            SessionId = sessionId,
            OwnerUserId = 42,
            DestinationSpaceId = 7,
            State = state.ToString(),
            TemporaryUploadPath = uploadPath,
            SourceSummaryJson = "{}",
            ValidatedPlanJson = validatedPlan == null ? null : JsonSerializer.Serialize(validatedPlan, JsonOptions),
            CreatedDate = DateTimeOffset.UtcNow,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1),
            LastStateChangedAt = DateTimeOffset.UtcNow
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    private static IReceiveContext<T> Context<T>(T message) where T : class, ICommand
    {
        var context = new Mock<IReceiveContext<T>>();
        context.SetupGet(c => c.Message).Returns(message);
        return context.Object;
    }

    private sealed class Harness
    {
        // Besides the one question every confirmation asks first: whether its owner reaches every project of the space.
        public int ResourcePermissionChecks => AuthorizationService.Invocations.Count(i => !((PermissionCheckRequest)i.Arguments[0]).ActsOnEveryProject);

        public Harness()
        {
            CurrentUser.SetupGet(u => u.Id).Returns(42);
            AuthorizationService
                .Setup(a => a.EnsurePermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>()))
                .Returns(Task.CompletedTask);
            TemporaryUploadSettings.SetupGet(s => s.MaxSessionAge).Returns(TimeSpan.FromHours(168));
            Sut = CreateSut(null, null);
        }

        // The handler only dispatches; the confirmation behaviour these tests pin lives in the real runner it calls.
        public ConfirmOctopusImportCommandHandler CreateSut(IOctopusImportExportSecretStore secretStore, IOctopusExportSecretsAccessor accessor)
            => new(CurrentUser.Object, CreateRunner(secretStore, accessor));

        public OctopusImportConfirmationRunner CreateRunner(IOctopusImportExportSecretStore secretStore = null, IOctopusExportSecretsAccessor accessor = null)
            => new(SessionDataProvider.Object, SessionService.Object, AuthorizationService.Object, PlanningPipeline.Object, ConfirmationOrchestrator.Object, BackgroundJobClient.Object, TemporaryUploadSettings.Object, TestUploadStores.LocalOnly(), secretStore, accessor);

        public Mock<ISquidBackgroundJobClient> BackgroundJobClient { get; } = new();

        public Mock<IOctopusImportTemporaryUploadSettings> TemporaryUploadSettings { get; } = new();

        public Mock<IOctopusImportSessionDataProvider> SessionDataProvider { get; } = new();

        public Mock<IOctopusImportSessionService> SessionService { get; } = new();

        public Mock<ICurrentUser> CurrentUser { get; } = new();

        public Mock<IAuthorizationService> AuthorizationService { get; } = new();

        public Mock<IOctopusImportPlanningPipeline> PlanningPipeline { get; } = new();

        public Mock<IOctopusImportConfirmationOrchestrator> ConfirmationOrchestrator { get; } = new();

        public ConfirmOctopusImportCommandHandler Sut { get; }
    }
}
