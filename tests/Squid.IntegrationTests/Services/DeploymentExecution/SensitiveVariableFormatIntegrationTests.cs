using System.Text;
using System.Text.Json;
using Autofac;
using Halibut;
using Squid.Calamari.Hardening;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.IntegrationTests.Base;
using Squid.Message.Contracts.Tentacle;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Variable;
using CalamariDecryptor = Squid.Calamari.Variables.SensitiveVariableDecryptor;

namespace Squid.IntegrationTests.Services.DeploymentExecution;

/// <summary>
/// S-08 through the real container: a Kubernetes agent's health check records its version in the real capabilities cache/store, and the
/// real <see cref="HalibutMachineExecutionStrategy"/> resolved from the container then picks the sensitive-variable envelope from it.
/// A current agent gets V2, an old one keeps getting V1, and the real Calamari decryptor reads both.
/// </summary>
public class SensitiveVariableFormatIntegrationTests : IntegrationTestBase<SensitiveVariableFormatIntegrationTests>
{
    private const string Secret = "S-08-integration-secret";

    public SensitiveVariableFormatIntegrationTests() : base("SensitiveVariableFormat", "squid_it_sensitive_variable_format")
    {
    }

    [Theory]
    [InlineData("1.9.12", "V2__")]
    [InlineData("1.6.9", "IV__")]
    public async Task DeployToAnAgent_EnvelopeFollowsTheVersionItsHealthCheckRecorded(string agentVersion, string expectedPrefix)
    {
        var machine = await InsertMachineAsync().ConfigureAwait(false);
        var factory = new Factory(agentVersion);

        await Run<KubernetesAgentHealthCheckStrategy, HealthCheckResult>(s => s.CheckHealthAsync(machine, null, CancellationToken.None), b => b.RegisterInstance(factory).As<IHalibutClientFactory>().SingleInstance()).ConfigureAwait(false);

        await Run<HalibutMachineExecutionStrategy>(s => s.ExecuteScriptAsync(Request(machine), CancellationToken.None), b => b.RegisterInstance(factory).As<IHalibutClientFactory>().SingleInstance()).ConfigureAwait(false);

        var file = factory.Started.Single().Files.Single(f => f.Name == "sensitiveVariables.json");
        byte[] cipher = null;

        await file.Contents.Receiver().ReadAsync(async (stream, token) =>
        {
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, token).ConfigureAwait(false);
            cipher = copy.ToArray();
        }, CancellationToken.None).ConfigureAwait(false);

        Encoding.ASCII.GetString(cipher, 0, 4).ShouldBe(expectedPrefix);
        new CalamariDecryptor(file.EncryptionPassword).Decrypt(cipher, EnforcementMode.Warn).ShouldContain(Secret);
    }

    [Fact]
    public async Task ResolverFromTheContainer_SharesTheProcessCache_AndColdMachinesAreV1()
    {
        var machine = await InsertMachineAsync().ConfigureAwait(false);

        // The cache is process-wide and ids restart per database: drop what an earlier test left for this id.
        await Run<IMachineRuntimeCapabilitiesCache>(c =>
        {
            c.Invalidate(machine.Id);
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        var cold = await Run<ISensitiveVariableFormatResolver, Squid.Message.Hardening.SensitiveVariableFormat>(r => Task.FromResult(r.ForMachine(machine.Id))).ConfigureAwait(false);

        cold.ShouldBe(Squid.Message.Hardening.SensitiveVariableFormat.V1);

        await Run<IMachineRuntimeCapabilitiesCache>(c =>
        {
            c.Store(machine.Id, new Dictionary<string, string>(), "1.9.12");
            return Task.CompletedTask;
        }).ConfigureAwait(false);

        var warm = await Run<ISensitiveVariableFormatResolver, Squid.Message.Hardening.SensitiveVariableFormat>(r => Task.FromResult(r.ForMachine(machine.Id))).ConfigureAwait(false);

        warm.ShouldBe(Squid.Message.Hardening.SensitiveVariableFormat.V2);
    }

    private static ScriptExecutionRequest Request(Machine machine) => new()
    {
        Machine = machine,
        ScriptBody = "echo hi",
        ExecutionMode = ExecutionMode.DirectScript,
        ReleaseVersion = "1.0.0",
        Variables = new List<VariableDto> { new() { Name = "Token", Value = Secret, IsSensitive = true } }
    };

    private async Task<Machine> InsertMachineAsync()
    {
        Machine machine = null;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            machine = new Machine
            {
                Name = $"s08-{Guid.NewGuid():N}",
                IsDisabled = false,
                Roles = "[]",
                EnvironmentIds = "[]",
                Endpoint = JsonSerializer.Serialize(new { CommunicationStyle = "KubernetesAgent", SubscriptionId = $"sub-{Guid.NewGuid():N}", Thumbprint = "AA11BB22" }),
                SpaceId = 1,
                Slug = $"s08-{Guid.NewGuid():N}"[..20]
            };

            await repository.InsertAsync(machine).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        }).ConfigureAwait(false);

        return machine;
    }

    private sealed class Factory : IHalibutClientFactory, IAsyncCapabilitiesService
    {
        private readonly string _agentVersion;

        public Factory(string agentVersion) => _agentVersion = agentVersion;

        public List<StartScriptCommand> Started { get; } = new();

        public Task<CapabilitiesResponse> GetCapabilitiesAsync(CapabilitiesRequest request)
            => Task.FromResult(new CapabilitiesResponse { AgentVersion = _agentVersion, SupportedServices = new List<string> { "IScriptService/v1" }, Metadata = new Dictionary<string, string> { ["os"] = "Linux" } });

        public IAsyncScriptService CreateClient(ServiceEndPoint endpoint) => new ScriptService(Started);

        public IAsyncCapabilitiesService CreateCapabilitiesClient(ServiceEndPoint endpoint) => this;

        public IAsyncClientFileTransferService CreateFileTransferClient(ServiceEndPoint endpoint) => throw new NotSupportedException();
    }

    private sealed class ScriptService : IAsyncScriptService
    {
        private static readonly ScriptTicket Ticket = new("s08");
        private readonly List<StartScriptCommand> _started;

        public ScriptService(List<StartScriptCommand> started) => _started = started;

        public Task<ScriptStatusResponse> StartScriptAsync(StartScriptCommand command)
        {
            _started.Add(command);
            return Task.FromResult(Status(ProcessState.Running));
        }

        public Task<ScriptStatusResponse> GetStatusAsync(ScriptStatusRequest request) => Task.FromResult(Status(ProcessState.Complete));

        public Task<ScriptStatusResponse> CompleteScriptAsync(CompleteScriptCommand command) => Task.FromResult(Status(ProcessState.Complete));

        public Task<ScriptStatusResponse> CancelScriptAsync(CancelScriptCommand command) => Task.FromResult(Status(ProcessState.Complete));

        private static ScriptStatusResponse Status(ProcessState state) => new(Ticket, state, 0, new List<ProcessOutput>(), 0);
    }
}
