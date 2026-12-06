using Autofac;
using Mediator.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Jobs;
using Squid.Core.Services.OctopusImport.Rest;
using Squid.E2ETests.Deployments;
using Squid.IntegrationTests.Base;
using Squid.IntegrationTests.Helpers;
using Squid.IntegrationTests.Services.OctopusImport;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.Deployments.Process;
using Shouldly;
using Xunit;

namespace Squid.E2ETests.AiAgents;

/// <summary>
/// Medium-mock tier: an AI agent confirms an Octopus import synchronously, through the real Mediator pipe (validation, the agent gate's call
/// context, the import orchestrator's nested step commands) into the real database, from a real-socket stub Octopus whose process has a
/// script step the mapper turns into a Squid step with a key the spec does not declare. The caller's origin is fixed to an AI-agent key and the
/// risk gate admits everything (the HTTP authentication and the space policy are covered by the AiAgent E2E tests); what is under test is that
/// the step commands the import sends in turn are the server's, not the agent's: they are saved with warnings instead of refusing the import.
/// The same step sent as the agent's own command is refused, which proves the origin is an agent's. Its own class (own database).
/// </summary>
[Trait("Category", "AiAgentE2E")]
public class AgentOctopusImportStepSpecE2ETests : IClassFixture<AgentOctopusImportStepSpecE2ETests.AgentImportFixture>
{
    private const int SpaceId = 1;
    private const string ApiKey = "API-E2E-AGENT-IMPORT-1";

    private readonly AgentImportFixture _fixture;

    public AgentOctopusImportStepSpecE2ETests(AgentImportFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task AgentConfirmsASynchronousImport_StepsItWritesInTurnAreSavedWithWarnings_NotRefused()
    {
        await using var octopus = StubWithScriptStep();
        var sessionId = await ReadAndValidateAsync(octopus);

        var confirm = await _fixture.Run<IMediator, Squid.Message.Commands.OctopusImport.ConfirmOctopusImportResponse>(mediator => OctopusImportHandlerFlow.ConfirmAsync(mediator, SpaceId, sessionId));

        confirm.Data.Session.State.ShouldBe(OctopusImportSessionState.Succeeded, confirm.Msg + " " + OctopusImportHandlerFlow.DescribeBlockers(confirm.Data.Session.Result?.Diagnostics ?? []));

        var properties = await _fixture.Run<SquidDbContext, List<string>>(db => db.Set<DeploymentActionProperty>().Select(p => p.PropertyName).ToListAsync());

        properties.ShouldContain("Squid.Action.Script.ScriptSource", "the imported step keeps the key the spec does not declare");
    }

    [Fact]
    public async Task TheSameStep_SentAsTheAgentsOwnCommand_IsRefused()
    {
        var command = new CreateDeploymentStepCommand { SpaceId = SpaceId, ProcessId = 1, Step = new CreateOrUpdateDeploymentStepModel { Name = "own", Actions = [new CreateOrUpdateDeploymentActionModel { Name = "run", ActionType = "Squid.Script", Properties = [new ActionPropertyModel { PropertyName = "Squid.Action.Script.ScriptBody", PropertyValue = "echo hi" }, new ActionPropertyModel { PropertyName = "Squid.Action.Script.ScriptSource", PropertyValue = "Inline" }] }] } };

        var refused = await Should.ThrowAsync<FluentValidation.ValidationException>(() => _fixture.Run<IMediator, CreateDeploymentStepResponse>(mediator => mediator.SendAsync<CreateDeploymentStepCommand, CreateDeploymentStepResponse>(command)));

        refused.Errors.ShouldHaveSingleItem().PropertyName.ShouldBe("Step.Actions[0].Properties[1].PropertyName");
    }

    private static StubOctopusServer StubWithScriptStep()
    {
        var octopus = StubOctopusServer.Start(ApiKey);
        var action = new Dictionary<string, object> { ["Id"] = "action-1", ["Name"] = "Say hello", ["ActionType"] = "Octopus.Script", ["Properties"] = new Dictionary<string, string> { ["Octopus.Action.Script.ScriptSource"] = "Inline", ["Octopus.Action.Script.Syntax"] = "Bash", ["Octopus.Action.Script.ScriptBody"] = "echo hello" } };
        var step = new Dictionary<string, object> { ["Id"] = "step-1", ["Name"] = "Say hello", ["Condition"] = "Success", ["StartTrigger"] = "StartAfterPrevious", ["PackageRequirement"] = "LetOctopusDecide", ["Properties"] = new Dictionary<string, string> { ["Octopus.Action.TargetRoles"] = "web" }, ["Actions"] = new[] { action } };

        octopus.Resources["projects/Projects-1/deploymentprocesses"] = new Dictionary<string, object> { ["Id"] = "deploymentprocess-Projects-1", ["ProjectId"] = "Projects-1", ["Steps"] = new[] { step } };

        return octopus;
    }

    private async Task<Guid> ReadAndValidateAsync(StubOctopusServer octopus) => await _fixture.Run<IMediator, Guid>(async mediator =>
    {
        var sessionId = (await OctopusImportHandlerFlow.ConnectAsync(mediator, SpaceId, octopus.BaseUri, ApiKey)).Data.Session.SessionId;
        await OctopusImportHandlerFlow.FetchHistoryUntilDoneAsync(mediator, SpaceId, sessionId, octopus.BaseUri, ApiKey);
        (await OctopusImportHandlerFlow.ExtractAsync(mediator, SpaceId, sessionId)).Code.ShouldBe(System.Net.HttpStatusCode.OK);

        var preview = (await OctopusImportHandlerFlow.PreviewAsync(mediator, SpaceId, sessionId)).Data.PreviewPlan;
        preview.HasBlockers.ShouldBeFalse(OctopusImportHandlerFlow.DescribeBlockers(OctopusImportHandlerFlow.AllDiagnostics(preview)));

        var validate = await OctopusImportHandlerFlow.ValidateAsync(mediator, SpaceId, sessionId, preview);
        validate.Code.ShouldBe(System.Net.HttpStatusCode.OK, customMessage: validate.Msg);

        return sessionId;
    });

    /// <summary>The pipeline fixture plus what the mediator-driven import needs, with every call coming from an AI-agent key the risk gate admits.</summary>
    public sealed class AgentImportFixture : DeploymentPipelineFixture<AgentOctopusImportStepSpecE2ETests>
    {
        protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
        {
            base.RegisterOverrides(builder, configuration);

            builder.RegisterType<HttpContextAccessor>().As<IHttpContextAccessor>().SingleInstance();
            builder.RegisterInstance(new OctopusRestOptions { AllowLoopback = true, ChunkDuration = TimeSpan.Zero });
            builder.RegisterInstance(OpenAuthorization()).As<IAuthorizationService>();
            builder.RegisterInstance(new MockSquidBackgroundJobClient()).As<ISquidBackgroundJobClient>();
            builder.RegisterInstance(Moq.Mock.Of<ICallerOriginAccessor>(o => o.IsAiAgent == true && o.Current == CallerOrigin.AiAgentKey)).As<ICallerOriginAccessor>();
            builder.RegisterInstance(Moq.Mock.Of<IAgentRiskGate>()).As<IAgentRiskGate>();
        }

        private static IAuthorizationService OpenAuthorization()
        {
            var authorization = new Moq.Mock<IAuthorizationService>();
            authorization.Setup(a => a.EnsurePermissionAsync(Moq.It.IsAny<PermissionCheckRequest>(), Moq.It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

            return authorization.Object;
        }
    }
}
