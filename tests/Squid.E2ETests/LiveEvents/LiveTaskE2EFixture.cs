using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Autofac;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Machines;
using Squid.Core.Settings.Halibut;
using Squid.Core.Settings.SelfCert;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Machine;
using Squid.Message.Constants;
using Squid.Message.Enums;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.E2ETests.LiveEvents;

/// <summary>
/// Two Squid servers over one database and one Redis. This fixture's own container is the one that works: a real agent polls it and runs the scripts of its deployments. The API host, on real Kestrel, is the one people are
/// connected to, so whatever they see went from the first server to the second. The second one's way to Redis can be cut.
/// </summary>
public class LiveTaskE2EFixture<TTestClass> : KestrelApiHostE2EFixture<TTestClass>
{
    private const string Role = "live-e2e";
    private const string RedisSetting = "RedisCacheConnectionString";

    private readonly int _pollingPort = FreePort();

    private DeploymentEnvironment _environment;
    private TentacleStub _agent;

    public TentacleStub Agent => _agent;

    /// <summary>What stands between the API host and Redis; the server that runs the deployments has its own way there.</summary>
    public CuttableTcpProxy RedisOfTheApi { get; private set; }

    /// <summary>The <c>LiveEvents</c> settings of the API host.</summary>
    protected virtual Dictionary<string, string> LiveEvents => [];

    protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
    {
        base.RegisterOverrides(builder, configuration);

        builder.RegisterInstance(new HalibutSetting { Polling = new PollingSettings { Enabled = true, Port = _pollingPort } }).AsSelf().SingleInstance();

        RedisOfTheApi = ProxyTo(AddressOf(configuration[RedisSetting]!));
    }

    protected override void ConfigureAppConfiguration(IConfigurationBuilder configuration)
    {
        base.ConfigureAppConfiguration(configuration);

        var redis = LifetimeScope.Resolve<IConfiguration>()[RedisSetting]!;

        configuration.AddInMemoryCollection(LiveEvents.ToDictionary(setting => $"LiveEvents:{setting.Key}", setting => setting.Value));
        configuration.AddInMemoryCollection(new Dictionary<string, string> { [RedisSetting] = redis.Replace(AddressOf(redis), RedisOfTheApi.Address) });
    }

    protected override async Task OnInitializedAsync()
    {
        await base.OnInitializedAsync();

        _agent = TentacleStub.CreatePolling(ThumbprintOfTheWorkingServer(), _pollingPort);
        _environment = await Run<IRepository, IUnitOfWork, DeploymentEnvironment>((repository, unitOfWork) => new TestDataBuilder(repository, unitOfWork).CreateEnvironmentAsync($"live-{Guid.NewGuid():N}"));

        await Run<IMachineRegistrationService>(machines => machines.RegisterTentaclePollingAsync(new RegisterTentaclePollingCommand { MachineName = "live-agent", Thumbprint = _agent.Thumbprint, SubscriptionId = _agent.SubscriptionId, Roles = Role, Environments = _environment.Name, AgentVersion = "1.0.0-test" }));
    }

    protected override async Task OnDisposingAsync()
    {
        await base.OnDisposingAsync();

        if (_agent != null) await _agent.DisposeAsync();

        RedisOfTheApi?.Dispose();
    }

    public Task<LiveHttpStream> FollowAsync(RoutingCaller caller, int taskId, string query = "", Credential credential = Credential.Jwt) => LiveHttpStream.OpenAsync(Client, LiveHttpStream.Request(caller, taskId, query, credential));

    /// <summary>A queued deployment that runs <paramref name="script"/> on the agent, once a person approved it when <paramref name="needsApproval"/>.</summary>
    public async Task<int> QueueDeploymentAsync(string script, bool needsApproval = false, string secret = null)
    {
        var taskId = 0;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var builder = new TestDataBuilder(repository, unitOfWork);
            var variables = await builder.CreateVariableSetAsync();
            var project = await builder.CreateProjectAsync(variables.Id);
            var process = await builder.CreateDeploymentProcessAsync();

            await builder.UpdateVariableSetOwnerAsync(variables, project.Id);
            await builder.UpdateProjectProcessIdAsync(project, process.Id);

            if (secret != null) await builder.CreateVariableAsync(variables.Id, "Live.Secret", secret, isSensitive: true);
            if (needsApproval) await AddStepAsync(builder, process.Id, 1, "Approve", SpecialVariables.ActionTypes.Manual, (SpecialVariables.Action.ManualInstructions, "Go?"));

            await AddStepAsync(builder, process.Id, 2, "Ship", SpecialVariables.ActionTypes.Script, ("Squid.Action.Script.ScriptBody", script), ("Squid.Action.Script.Syntax", "Bash"));

            var channel = await builder.CreateChannelAsync(project.Id, project.LifecycleId);
            var release = await builder.CreateReleaseAsync(project.Id, channel.Id);
            var deployment = new Deployment { Name = "live", SpaceId = 1, ChannelId = channel.Id, ProjectId = project.Id, ReleaseId = release.Id, EnvironmentId = _environment.Id, DeployedBy = 1, CreatedDate = DateTimeOffset.UtcNow, Json = string.Empty };
            var task = new ServerTask { Name = "live", Description = "live", QueueTime = DateTimeOffset.UtcNow, State = TaskState.Pending, ServerTaskType = "Deploy", ProjectId = project.Id, EnvironmentId = _environment.Id, SpaceId = 1, LastModifiedDate = DateTimeOffset.UtcNow, BusinessProcessState = "Queued", StateOrder = 1, Weight = 1, JSON = string.Empty, ServerNodeId = Guid.NewGuid(), DataVersion = [] };

            await repository.InsertAsync(task);
            await unitOfWork.SaveChangesAsync();

            deployment.TaskId = task.Id;
            await repository.InsertAsync(deployment);
            await unitOfWork.SaveChangesAsync();

            taskId = task.Id;
        });

        return taskId;
    }

    /// <summary>Runs the deployment to its end on the server the agent is connected to.</summary>
    public Task RunDeploymentAsync(int taskId, bool resume = false) => Run<IDeploymentTaskExecutor>(executor => executor.ProcessAsync(taskId, CancellationToken.None, resume));

    private static async Task AddStepAsync(TestDataBuilder builder, int processId, int order, string name, string actionType, params (string, string)[] properties)
    {
        var step = await builder.CreateDeploymentStepAsync(processId, order, name);
        var action = await builder.CreateDeploymentActionAsync(step.Id, 1, name, actionType);

        await builder.CreateActionPropertiesAsync(action.Id, properties);

        if (actionType != SpecialVariables.ActionTypes.Script) return;

        await builder.CreateStepPropertiesAsync(step.Id, (SpecialVariables.Step.TargetRoles, Role));
        await builder.CreateActionMachineRolesAsync(action.Id, Role);
    }

    private async Task<TR> Run<T1, T2, TR>(Func<T1, T2, Task<TR>> action)
    {
        TR result = default;

        await Run<T1, T2>(async (first, second) => result = await action(first, second));

        return result;
    }

    private string ThumbprintOfTheWorkingServer()
    {
        var setting = LifetimeScope.Resolve<SelfCertSetting>();
        using var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(setting.Base64), setting.Password);

        return certificate.Thumbprint;
    }

    private static string AddressOf(string redis) => redis.Split(',')[0];

    private static CuttableTcpProxy ProxyTo(string address)
    {
        var (host, port) = (address.Split(':')[0], int.Parse(address.Split(':')[1]));

        try
        {
            using var probe = new TcpClient(host, port);
        }
        catch (SocketException)
        {
            throw new InvalidOperationException($"Redis is not reachable at {address} ({RedisSetting} in tests/Squid.E2ETests/appsettings.json). Two servers tell each other what changed through it. Start one locally with: docker run -d --name squid-redis -p 6379:6379 redis:7");
        }

        return new CuttableTcpProxy(host, port);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
