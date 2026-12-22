using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.OctopusImport.Secrets;
using Squid.Core.Services.Security;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Deployments.Variable;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;
using ServerTaskEntity = Squid.Core.Persistence.Entities.Deployments.ServerTask;
using EnvironmentEntity = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Deployments.PromptedVariables;

/// <summary>
/// The run's side of prompted values: the prepare phase decrypts what a deployment stored in <c>sensitiveFormValues</c>, so a required sensitive
/// prompt counts as answered and its variable carries the value; a deployment without any reads exactly its <c>formValues</c>, as before. A missing
/// required prompt refuses only a deployment an AI agent created; any other runs on with a warning.
/// </summary>
public sealed class PrepareDeploymentSensitivePromptTests
{
    private readonly Mock<IAtRestSecretProtector> _protector = new();
    private readonly Mock<IImportedSecretPreflight> _preflight = new();
    private IReadOnlyList<VariableDto> _seen;

    public PrepareDeploymentSensitivePromptTests()
    {
        _protector.Setup(p => p.Unprotect("v2:cipher", PromptedFormValues.Context)).Returns("s3cret");
        _preflight.Setup(p => p.FindMissingAsync(It.IsAny<int>(), It.IsAny<IReadOnlyList<VariableDto>>(), It.IsAny<VariableScopeContext>(), It.IsAny<CancellationToken>()))
            .Callback((int _, IReadOnlyList<VariableDto> variables, VariableScopeContext _, CancellationToken _) => _seen = variables.Select(v => new VariableDto(v)).ToList())
            .ReturnsAsync([]);
    }

    [Fact]
    public async Task AStoredSensitiveValue_AnswersTheRequiredPrompt_Decrypted_AndIsMasked()
    {
        await RunAsync(new DeploymentRequestPayload { EnforcePrompts = true, SensitiveFormValues = new Dictionary<string, string> { ["Db.Password"] = "v2:cipher" } }, sensitive: false);

        _seen.Single(v => v.Name == "Db.Password").Value.ShouldBe("s3cret");
        _seen.Single(v => v.Name == "Db.Password").IsSensitive.ShouldBeTrue("a value given as sensitive is masked like any sensitive variable's");
    }

    // A prompt scoped to another environment is not this deployment's: even an agent's deployment is not refused for it.
    [Fact]
    public async Task APromptScopedToAnotherEnvironment_DoesNotRefuseTheDeployment()
    {
        await RunAsync(new DeploymentRequestPayload { EnforcePrompts = true }, scopes: [new VariableScopeDto { ScopeType = VariableScopeType.Environment, ScopeValue = "99" }]);

        _seen.Single(v => v.Name == "Db.Password").Value.ShouldBeEmpty();
    }

    // What a REST or CI caller sends for a sensitive prompt in formValues: stored encrypted, and the run reads the very value it read before.
    [Fact]
    public async Task APlainValueForASensitivePrompt_StoredEncrypted_IsTheValueTheRunReads()
    {
        var variables = new[] { new VariableDto { Name = "Db.Password", IsSensitive = true, PromptLabel = "Database password", PromptRequired = true } };
        var given = new Dictionary<string, string> { ["Db.Password"] = "s3cret" };
        _protector.Setup(p => p.Protect("s3cret", PromptedFormValues.Context)).Returns("v2:cipher");

        var (form, sensitive) = PromptedFormValues.SeparateSensitive(given, null, variables);
        var stored = new DeploymentRequestPayload { EnforcePrompts = true, FormValues = form, SensitiveFormValues = PromptedFormValues.Protected(sensitive, _protector.Object) };

        await RunAsync(new DeploymentRequestPayload { EnforcePrompts = true, FormValues = given }, sensitive: true);
        var before = _seen.Single(v => v.Name == "Db.Password").Value;
        await RunAsync(stored, sensitive: true);

        stored.FormValues.ShouldBeEmpty();
        stored.SensitiveFormValues.Values.ShouldBe(["v2:cipher"]);
        _seen.Single(v => v.Name == "Db.Password").Value.ShouldBe(before);
        _seen.Single(v => v.Name == "Db.Password").Value.ShouldBe("s3cret");
    }

    [Fact]
    public async Task AnAgentsDeployment_WithoutTheValue_IsRefused_AndNothingIsDecrypted()
    {
        await Should.ThrowAsync<DeploymentValidationException>(() => RunAsync(new DeploymentRequestPayload { EnforcePrompts = true }));

        _protector.VerifyNoOtherCalls();
    }

    // Any other deployment (the UI, REST, an imported one) runs as it always did: a missing required prompt is a warning, the variable stays empty.
    [Fact]
    public async Task AnyOtherDeployment_WithoutTheValue_RunsOn_WithTheVariableEmpty()
    {
        await RunAsync(new DeploymentRequestPayload());

        _seen.Single(v => v.Name == "Db.Password").Value.ShouldBeEmpty();
    }

    private async Task RunAsync(DeploymentRequestPayload payload, bool sensitive = true, List<VariableScopeDto> scopes = null)
    {
        var snapshots = new Mock<IDeploymentSnapshotService>();
        snapshots.Setup(s => s.LoadProcessSnapshotAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDto { Id = 1, Data = new DeploymentProcessSnapshotDataDto() });

        var resolver = new Mock<IDeploymentVariableResolver>();
        resolver.Setup(r => r.ResolveVariablesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>())).ReturnsAsync([new VariableDto { Name = "Db.Password", Value = "", IsSensitive = sensitive, PromptLabel = "Database password", PromptRequired = true, Scopes = scopes ?? [] }]);

        var targets = new Mock<IDeploymentTargetFinder>();
        targets.Setup(f => f.FindTargetsAsync(It.IsAny<Deployment>(), It.IsAny<CancellationToken>())).ReturnsAsync([new Machine { Id = 1, Name = "m" }]);

        var phase = new PrepareDeploymentPhase(snapshots.Object, resolver.Object, targets.Object, new Mock<IDeploymentDataProvider>().Object, new Mock<IActionHandlerRegistry>().Object, new Lazy<IAtRestSecretProtector>(() => _protector.Object), null, _preflight.Object);

        await phase.ExecuteAsync(new DeploymentTaskContext
        {
            ServerTaskId = 7,
            Task = new ServerTaskEntity { Id = 7 },
            Deployment = new Deployment { Id = 1, SpaceId = 5, EnvironmentId = 3, ChannelId = 4, ProcessSnapshotId = 1, DeploymentRequestPayload = payload },
            Release = new ReleaseEntity { Id = 1, Version = "1.0.0" },
            Environment = new EnvironmentEntity { Id = 3, Name = "Production" },
            Channel = new Channel { Id = 4, Name = "Default" },
            Variables = new List<VariableDto>(),
            SelectedPackages = new List<ReleaseSelectedPackage>()
        }, CancellationToken.None);
    }
}
