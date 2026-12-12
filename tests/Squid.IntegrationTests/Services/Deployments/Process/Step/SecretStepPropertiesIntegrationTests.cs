using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.DeploymentExecution.Pipeline;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.Deployments.Process;
using Squid.Core.Services.Deployments.Process.Step;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Security;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Events.Deployments.Step;
using Squid.Message.Models.Deployments.Process;

namespace Squid.IntegrationTests.Services.Deployments.Process.Step;

/// <summary>
/// Secret step properties on a real Postgres database through the production step service, data providers and snapshot service: a secret key the
/// action type catalog marks is stored encrypted and read back masked; the mask sent back (a UI round trip) keeps the stored value, a Kubernetes
/// Secret's data value by value; a plain row from before reads masked and is encrypted the next time the step is saved; the process snapshot
/// carries the value as stored and only the deployment decrypts it.
/// </summary>
public class SecretStepPropertiesIntegrationTests : IntegrationTestBase<SecretStepPropertiesIntegrationTests>
{
    private const string Pool = "Squid.Action.IISWebSite.ApplicationPoolPassword";
    private const string SiteName = "Squid.Action.IISWebSite.WebSiteName";
    private const string SecretValues = "Squid.Action.KubernetesContainers.SecretValues";
    private const string Mask = SecretActionProperties.MaskedValue;

    public SecretStepPropertiesIntegrationTests() : base("SecretStepProperties", "squid_it_secret_step_properties")
    {
    }

    [Fact]
    public async Task Create_StoresTheSecretEncrypted_AndEveryReadAnswersItMasked()
    {
        var processId = await SeedProcessAsync();
        var secret = $"pool-{Guid.NewGuid():N}";

        var created = await CreateIisStepAsync(processId, secret);
        var read = await Run<IDeploymentStepService, DeploymentStepDto>(async s => (await s.GetDeploymentStepByIdAsync(created.Id, CancellationToken.None)).Data);
        var process = await Run<IDeploymentProcessService, DeploymentProcessDto>(s => s.GetDeploymentProcessByIdAsync(processId, CancellationToken.None));

        (await StoredAsync(ActionId(created), Pool)).ShouldStartWith("SQUID_ENCRYPTED");
        (await PlainAsync(ActionId(created), Pool)).ShouldBe(secret);
        (await StoredAsync(ActionId(created), SiteName)).ShouldBe("Orders", "a property that is not secret is stored as it came");

        foreach (var answer in new[] { created, read, process.Steps.Single() })
        {
            Value(answer, Pool).ShouldBe(Mask);
            Value(answer, SiteName).ShouldBe("Orders");
        }
    }

    [Fact]
    public async Task Update_TheMaskSentBack_KeepsTheValue_ANewValueReplacesIt_AndLeavingItOutClearsIt()
    {
        var processId = await SeedProcessAsync();
        var created = await CreateIisStepAsync(processId, "first");

        await UpdateAsync(created, Read(created));

        (await PlainAsync(ActionId(created), Pool)).ShouldBe("first", "a step sent back as it was read keeps its secret");

        await UpdateAsync(created, Read(created, (Pool, "second")));

        (await PlainAsync(ActionId(created), Pool)).ShouldBe("second");

        await UpdateAsync(created, Read(created).Where(p => p.PropertyName != Pool).ToList());

        (await StoredAsync(ActionId(created), Pool)).ShouldBeNull("a secret the write leaves out is gone, like any property");
    }

    [Fact]
    public async Task APlainRowFromBefore_ReadsMasked_AndIsEncryptedTheNextTimeTheStepIsSaved()
    {
        var (stepId, actionId) = await SeedLegacyIisStepAsync("legacy-pw", await SeedProcessAsync());

        var read = await Run<IDeploymentStepService, DeploymentStepDto>(async s => (await s.GetDeploymentStepByIdAsync(stepId, CancellationToken.None)).Data);

        Value(read, Pool).ShouldBe(Mask);
        (await StoredAsync(actionId, Pool)).ShouldBe("legacy-pw");

        await UpdateAsync(read, Read(read));

        (await StoredAsync(actionId, Pool)).ShouldStartWith("SQUID_ENCRYPTED");
        (await PlainAsync(actionId, Pool)).ShouldBe("legacy-pw");
    }

    [Fact]
    public async Task AKubernetesSecretsData_ReadsWithItsNames_AndKeepsEachMaskedValue_ByName()
    {
        var processId = await SeedProcessAsync();
        var created = await CreateStepAsync(processId, "Squid.KubernetesDeploySecret", ("Squid.Action.KubernetesContainers.SecretName", "app"), (SecretValues, "{\"API_TOKEN\":\"t-1\",\"DB\":\"d-1\"}"));

        Value(created, SecretValues).ShouldBe("{\"API_TOKEN\":\"********\",\"DB\":\"********\"}");

        // The UI's editor sends the map back as [{Key, Value}], one value edited and one added.
        await UpdateAsync(created, Read(created, (SecretValues, "[{\"Key\":\"API_TOKEN\",\"Value\":\"********\"},{\"Key\":\"DB\",\"Value\":\"d-2\"},{\"Key\":\"NEW\",\"Value\":\"n-1\"}]")));

        (await PlainAsync(ActionId(created), SecretValues)).ShouldBe("[{\"Key\":\"API_TOKEN\",\"Value\":\"t-1\"},{\"Key\":\"DB\",\"Value\":\"d-2\"},{\"Key\":\"NEW\",\"Value\":\"n-1\"}]");
    }

    // The snapshot is what a release keeps and a deployment runs: it holds the value as stored, and only the deployment decrypts it.
    [Fact]
    public async Task TheProcessSnapshot_CarriesTheValueAsStored_AndTheStepsADeploymentRunsGetItPlain()
    {
        var processId = await SeedProcessAsync();

        await CreateIisStepAsync(processId, "snap-pw");
        await SeedLegacyIisStepAsync("legacy-pw", processId);

        await Run<IDeploymentSnapshotService, IAtRestSecretProtector>(async (snapshots, protector) =>
        {
            var snapshot = await snapshots.LoadProcessSnapshotAsync((await snapshots.SnapshotProcessFromIdAsync(processId)).Id);
            var stored = snapshot.Data.StepSnapshots.SelectMany(s => s.ActionSnapshots).Select(a => a.Properties[Pool]).ToList();
            var steps = ProcessSnapshotStepConverter.Convert(snapshot);

            stored.ShouldNotContain("snap-pw");
            stored.ShouldContain("legacy-pw", "a plain row from before is snapshotted as it is stored");
            stored.Count(v => v.StartsWith("SQUID_ENCRYPTED")).ShouldBe(1);

            SecretActionProperties.Unprotect(steps.SelectMany(s => s.Actions).SelectMany(a => a.Properties), new Lazy<IAtRestSecretProtector>(protector));

            steps.SelectMany(s => s.Actions).Select(a => a.Properties.Single(p => p.PropertyName == Pool).PropertyValue).ShouldBe(["snap-pw", "legacy-pw"], ignoreOrder: true);
        });
    }

    // The deployment decrypts through the prepare phase the container builds: its protector is required, so the phase cannot be built without one.
    [Fact]
    public async Task ThePreparePhase_TheContainerBuilds_HasTheAtRestProtector()
    {
        await Run<IEnumerable<IDeploymentPipelinePhase>>(phases =>
        {
            var prepare = phases.OfType<PrepareDeploymentPhase>().ShouldHaveSingleItem();
            var protector = typeof(PrepareDeploymentPhase).GetFields(System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).Single(f => f.FieldType == typeof(Lazy<IAtRestSecretProtector>)).GetValue(prepare) as Lazy<IAtRestSecretProtector>;

            protector.ShouldNotBeNull().Value.ShouldBeOfType<AtRestSecretProtector>();

            return Task.CompletedTask;
        });
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private Task<DeploymentStepDto> CreateIisStepAsync(int processId, string password) => CreateStepAsync(processId, "Squid.DeployToIISWebSite", (SiteName, "Orders"), (Pool, password));

    private async Task<DeploymentStepDto> CreateStepAsync(int processId, string actionType, params (string Key, string Value)[] properties)
    {
        var command = new CreateDeploymentStepCommand { ProcessId = processId, Step = new CreateOrUpdateDeploymentStepModel { Name = $"step-{Guid.NewGuid():N}", StepType = "Action", Condition = "Success", Actions = [new CreateOrUpdateDeploymentActionModel { Name = "act", ActionType = actionType, Properties = properties.Select(p => new ActionPropertyModel { PropertyName = p.Key, PropertyValue = p.Value }).ToList() }] } };

        return await Run<IDeploymentStepService, DeploymentStepDto>(async s => (await s.CreateDeploymentStepAsync(command, CancellationToken.None)).Data);
    }

    // What a client sends back: the step's properties as read, with some replaced.
    private static List<ActionPropertyModel> Read(DeploymentStepDto step, params (string Key, string Value)[] replaced) => step.Actions.Single().Properties.Select(p => new ActionPropertyModel { PropertyName = p.PropertyName, PropertyValue = replaced.FirstOrDefault(r => r.Key == p.PropertyName).Value ?? p.PropertyValue }).ToList();

    private async Task UpdateAsync(DeploymentStepDto step, List<ActionPropertyModel> properties)
    {
        var action = step.Actions.Single();
        var command = new UpdateDeploymentStepCommand { Id = step.Id, Step = new CreateOrUpdateDeploymentStepModel { Name = step.Name, StepType = "Action", Condition = "Success", Actions = [new CreateOrUpdateDeploymentActionModel { Id = action.Id, Name = action.Name, ActionType = action.ActionType, Properties = properties }] } };

        await Run<IDeploymentStepService>(s => s.UpdateDeploymentStepAsync(command, CancellationToken.None));
    }

    private static string Value(DeploymentStepDto step, string key) => step.Actions.Single().Properties.Single(p => p.PropertyName == key).PropertyValue;

    private static int ActionId(DeploymentStepDto step) => step.Actions.Single().Id;

    private Task<string> StoredAsync(int actionId, string key) => Run<IRepository, string>(repository => repository.QueryNoTracking<DeploymentActionProperty>(p => p.ActionId == actionId && p.PropertyName == key).Select(p => p.PropertyValue).SingleOrDefaultAsync());

    private async Task<string> PlainAsync(int actionId, string key)
    {
        var stored = await StoredAsync(actionId, key);

        return await Run<IAtRestSecretProtector, string>(protector => Task.FromResult(protector.Unprotect(stored, SecretActionProperties.KdfScope)));
    }

    // A step saved before secrets were encrypted: its rows written as they came, not through the data provider.
    private async Task<(int StepId, int ActionId)> SeedLegacyIisStepAsync(string password, int processId)
    {
        var ids = (0, 0);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var step = await builder.CreateDeploymentStepAsync(processId, 2, "Legacy IIS");
            var action = await builder.CreateDeploymentActionAsync(step.Id, 1, "IIS", actionType: "Squid.DeployToIISWebSite");

            await builder.CreateActionPropertiesAsync(action.Id, (SiteName, "Legacy"), (Pool, password));

            ids = (step.Id, action.Id);
        });

        return ids;
    }

    private async Task<int> SeedProcessAsync()
    {
        var process = default(DeploymentProcess);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => process = await new TestDataBuilder(repository, unitOfWork).CreateProjectDeploymentProcessAsync());

        return process.Id;
    }
}
