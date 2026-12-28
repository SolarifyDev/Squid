using System.Linq;
using System.Linq.Expressions;
using System.Text.Json;
using Mediator.Net;
using Microsoft.Extensions.Configuration;
using Squid.Core.Middlewares.DryRun;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Plans.Previewers;
using Squid.Core.Services.Plans.Reach;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Plans;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Deployments.Runbook;
using Squid.Message.Models.Events;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;
using SquidRunbook = Squid.Core.Persistence.Entities.Deployments.Runbook;

namespace Squid.UnitTests.Services.Plans;

public class RunbookProtectedEnvironmentTests
{
    private const int SpaceId = 1;
    private const int OtherSpaceId = 2;
    private const int ProjectId = 10;
    private const int DevEnvId = 101;
    private const int ProdEnvId = 102;
    private const int OtherSpaceProdEnvId = 201;

    [Fact]
    public async Task RunbookReachContributor_RestrictedRunbook_ReturnsAllowedEnvironmentIds()
    {
        var repo = Repo(
            [new SquidRunbook { Id = 1, SpaceId = SpaceId, ProjectId = ProjectId, AllowedEnvironmentIds = [DevEnvId] }],
            [Env(DevEnvId, SpaceId, false), Env(ProdEnvId, SpaceId, true)]);

        var contributor = new RunbookReachContributor(repo.Object);

        var reached = await contributor.EnvironmentIdsAsync([1], CancellationToken.None);

        contributor.Kind.ShouldBe(ResourceKind.Runbook);
        reached.ShouldBe([DevEnvId]);
    }

    [Fact]
    public async Task RunbookReachContributor_UnrestrictedRunbook_ReturnsAllEnvironmentsInItsSpaceOnly()
    {
        var repo = Repo(
            [new SquidRunbook { Id = 1, SpaceId = SpaceId, ProjectId = ProjectId, AllowedEnvironmentIds = [] }],
            [Env(DevEnvId, SpaceId, false), Env(ProdEnvId, SpaceId, true), Env(OtherSpaceProdEnvId, OtherSpaceId, true)]);

        var contributor = new RunbookReachContributor(repo.Object);

        var reached = await contributor.EnvironmentIdsAsync([1], CancellationToken.None);

        reached.ShouldBe([DevEnvId, ProdEnvId], ignoreOrder: true);
    }

    [Fact]
    public async Task UpdateRunbook_WideningAllowedEnvironmentIdsToEmpty_ReportsProtectedEnvironment_AndEscalatesPlanRisk()
    {
        // Stored Runbook is restricted to non-protected Dev only; widening AllowedEnvironmentIds to [] opens it to Prod.
        var runbook = new SquidRunbook { Id = 5, SpaceId = SpaceId, ProjectId = ProjectId, AllowedEnvironmentIds = [DevEnvId] };
        var command = new UpdateRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel { Name = "Restart", AllowedEnvironmentIds = [] }
        };

        var reasons = BuildReasons([runbook], [Env(DevEnvId, SpaceId, false), Env(ProdEnvId, SpaceId, true), Env(OtherSpaceProdEnvId, OtherSpaceId, true)]);

        var directReasons = await reasons.OfMessageAsync([SpaceId], command, CancellationToken.None);
        var direct = directReasons.ShouldHaveSingleItem();
        direct.Code.ShouldBe(PlanRiskReasonDto.ProtectedEnvironment);
        direct.EnvironmentId.ShouldBe(ProdEnvId);

        var plan = await PreviewAsAiAgentAsync(command, typeof(UpdateRunbookResponse), "Runbook_Update", runbook, reasons);
        plan.Risk.ShouldBe(ChangeRisk.High);
        plan.RequiresConfirmation.ShouldBeTrue();
        plan.Operations.Single().RiskReasons.ShouldHaveSingleItem().EnvironmentId.ShouldBe(ProdEnvId);
    }

    [Fact]
    public async Task UpdateRunbook_AlreadyBoundToProtectedEnvironment_PreservingPolicy_ReportsProtectedEnvironment_AndEscalatesPlanRisk()
    {
        var runbook = new SquidRunbook { Id = 6, SpaceId = SpaceId, ProjectId = ProjectId, AllowedEnvironmentIds = [ProdEnvId] };
        var command = new UpdateRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel { Name = "Renamed", AllowedEnvironmentIds = null }
        };

        var reasons = BuildReasons([runbook], [Env(DevEnvId, SpaceId, false), Env(ProdEnvId, SpaceId, true)]);

        var directReasons = await reasons.OfMessageAsync([SpaceId], command, CancellationToken.None);
        directReasons.ShouldHaveSingleItem().EnvironmentId.ShouldBe(ProdEnvId);

        var plan = await PreviewAsAiAgentAsync(command, typeof(UpdateRunbookResponse), "Runbook_Update", runbook, reasons);
        plan.Risk.ShouldBe(ChangeRisk.High);
        plan.RequiresConfirmation.ShouldBeTrue();
        plan.Operations.Single().RiskReasons.ShouldHaveSingleItem().EnvironmentId.ShouldBe(ProdEnvId);
    }

    [Fact]
    public async Task UpdateRunbook_RestrictedToNonProtectedEnvironment_PreservingPolicy_DoesNotEscalateRisk()
    {
        var runbook = new SquidRunbook { Id = 7, SpaceId = SpaceId, ProjectId = ProjectId, AllowedEnvironmentIds = [DevEnvId] };
        var command = new UpdateRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = ProjectId,
            SpaceId = SpaceId,
            Runbook = new UpdateRunbookModel { Name = "Renamed", AllowedEnvironmentIds = null }
        };

        var reasons = BuildReasons([runbook], [Env(DevEnvId, SpaceId, false), Env(ProdEnvId, SpaceId, true)]);

        var directReasons = await reasons.OfMessageAsync([SpaceId], command, CancellationToken.None);
        directReasons.ShouldBeEmpty();

        var plan = await PreviewAsAiAgentAsync(command, typeof(UpdateRunbookResponse), "Runbook_Update", runbook, reasons);
        plan.Risk.ShouldBe(ChangeRisk.Medium);
        plan.RequiresConfirmation.ShouldBeFalse();
        plan.Operations.Single().RiskReasons.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(new[] { ProdEnvId }, true)]
    [InlineData(new int[0], true)]
    [InlineData(new[] { DevEnvId }, false)]
    public async Task PublishRunbook_EscalatesRiskWhenRunbookReachesProtectedEnvironment(int[] allowedEnvironmentIds, bool expectsProtected)
    {
        var runbook = new SquidRunbook { Id = 8, SpaceId = SpaceId, ProjectId = ProjectId, AllowedEnvironmentIds = allowedEnvironmentIds };
        var command = new PublishRunbookCommand
        {
            Id = runbook.Id,
            ProjectId = ProjectId,
            SpaceId = SpaceId
        };

        var reasons = BuildReasons([runbook], [Env(DevEnvId, SpaceId, false), Env(ProdEnvId, SpaceId, true)]);

        var directReasons = await reasons.OfMessageAsync([SpaceId], command, CancellationToken.None);
        var plan = await PreviewAsAiAgentAsync(command, typeof(PublishRunbookResponse), "Runbook_Publish", runbook, reasons);

        if (expectsProtected)
        {
            directReasons.ShouldHaveSingleItem().EnvironmentId.ShouldBe(ProdEnvId);
            plan.Risk.ShouldBe(ChangeRisk.High);
            plan.RequiresConfirmation.ShouldBeTrue();
            plan.Operations.Single().RiskReasons.ShouldHaveSingleItem().EnvironmentId.ShouldBe(ProdEnvId);
        }
        else
        {
            directReasons.ShouldBeEmpty();
            plan.Risk.ShouldBe(ChangeRisk.Medium);
            plan.RequiresConfirmation.ShouldBeFalse();
            plan.Operations.Single().RiskReasons.ShouldBeEmpty();
        }
    }

    private static ProtectedEnvironmentReasons BuildReasons(SquidRunbook[] runbooks, DeploymentEnvironment[] environments)
    {
        var repo = Repo(runbooks, environments);
        var reach = new EnvironmentReach([new EnvironmentReachContributor(), new RunbookReachContributor(repo.Object)]);
        var resolvers = ResolversFor(runbooks);

        return new ProtectedEnvironmentReasons(repo.Object, resolvers, reach, new Lazy<IEnumerable<IOperationPreviewer>>(() => []));
    }

    private static async Task<PlanDto> PreviewAsAiAgentAsync(object command, Type responseType, string operationId, SquidRunbook runbook, IProtectedEnvironmentReasons protectedEnvironments)
    {
        var mediator = new Mock<IMediator>();
        mediator.Setup(m => m.SendAsync<UpdateRunbookCommand, UpdateRunbookResponse>(It.IsAny<UpdateRunbookCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DryRunHaltException(typeof(UpdateRunbookCommand)));
        mediator.Setup(m => m.SendAsync<PublishRunbookCommand, PublishRunbookResponse>(It.IsAny<PublishRunbookCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DryRunHaltException(typeof(PublishRunbookCommand)));

        var authorization = new Mock<IAuthorizationService>();
        authorization.Setup(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PermissionCheckResult.Authorized());

        var user = new Mock<ICurrentUser>();
        user.SetupGet(u => u.Id).Returns(42);

        var provenance = new Mock<IRequestProvenanceAccessor>();
        provenance.SetupGet(p => p.Current).Returns(new RequestProvenance(EventIdentityEstablishedWith.ApiKey, 9, null));

        var origin = new Mock<ICallerOriginAccessor>();
        origin.SetupGet(o => o.Current).Returns(CallerOrigin.AiAgentKey);
        origin.SetupGet(o => o.IsAiAgent).Returns(true);

        var stamps = new Mock<IResourceStateStamps>();
        stamps.Setup(s => s.StampAsync(It.IsAny<ResourceKind>(), It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<int, string>());

        var key = new JwtSymmetricKeySetting(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "runbook-protected-env-tests" }).Build());
        var binder = new SingleOpBinder(new BoundOperation(command, "PUT", responseType, ["Id"], []));

        var service = new PlanService(
            binder,
            mediator.Object,
            new DryRunScope(),
            new HttpAgentCallContext(),
            ResolversFor([runbook]),
            authorization.Object,
            user.Object,
            provenance.Object,
            origin.Object,
            stamps.Object,
            new PlanRequestHash(key),
            new PlanTokenCodec(key),
            new PlanSetting(),
            [],
            protectedEnvironments,
            Mock.Of<IAppliedPlans>(),
            Mock.Of<IRepository>(),
            Mock.Of<IUnitOfWork>(),
            Mock.Of<IEventService>(),
            Mock.Of<IPlanSecretResolver>(),
            Mock.Of<IAgentRiskGate>(),
            Mock.Of<IPlanApprovals>(),
            Mock.Of<IPlanApprovalRequesters>(), Mock.Of<IPersonBehindCall>(),
            Mock.Of<IAssistantRunAccessor>(),
            Mock.Of<Squid.Core.Services.Assistant.Writes.IAssistantWritePolicy>(),
            Mock.Of<Squid.Core.Services.Errors.IFaultReader>());

        return await service.PreviewAsync(new CreatePlanRequest
        {
            SpaceId = SpaceId,
            Operations = [new PlanOperationDto { Ref = "op", OperationId = operationId, Body = JsonDocument.Parse("{}").RootElement }]
        }, CancellationToken.None);
    }

    private static IResourceScopeResolverRegistry ResolversFor(SquidRunbook[] runbooks)
    {
        var runbookResolver = new Mock<IResourceScopeResolver>();
        runbookResolver.SetupGet(r => r.Kind).Returns(ResourceKind.Runbook);
        runbookResolver.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<int> ids, CancellationToken _) =>
                runbooks.Where(rb => ids.Contains(rb.Id))
                    .Select(rb => new LocatedResource(ResourceKind.Runbook, rb.Id, rb.SpaceId, [new ResourceScopeTarget(ProjectId: rb.ProjectId)]))
                    .ToList());

        var projectResolver = new Mock<IResourceScopeResolver>();
        projectResolver.SetupGet(r => r.Kind).Returns(ResourceKind.Project);
        projectResolver.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyCollection<int> ids, CancellationToken _) =>
                ids.Select(id => new LocatedResource(ResourceKind.Project, id, SpaceId, [new ResourceScopeTarget(ProjectId: id)])).ToList());

        var registry = new Mock<IResourceScopeResolverRegistry>();
        registry.Setup(r => r.Get(ResourceKind.Runbook)).Returns(runbookResolver.Object);
        registry.Setup(r => r.Get(ResourceKind.Project)).Returns(projectResolver.Object);
        return registry.Object;
    }

    private static Mock<IRepository> Repo(SquidRunbook[] runbooks, DeploymentEnvironment[] environments)
    {
        var repo = new Mock<IRepository>();

        repo.Setup(r => r.QueryNoTracking<SquidRunbook>(It.IsAny<Expression<Func<SquidRunbook, bool>>>()))
            .Returns((Expression<Func<SquidRunbook, bool>> predicate) =>
                (predicate == null ? runbooks.AsQueryable() : runbooks.AsQueryable().Where(predicate)).BuildMock());

        repo.Setup(r => r.QueryNoTracking<DeploymentEnvironment>(It.IsAny<Expression<Func<DeploymentEnvironment, bool>>>()))
            .Returns((Expression<Func<DeploymentEnvironment, bool>> predicate) =>
                (predicate == null ? environments.AsQueryable() : environments.AsQueryable().Where(predicate)).BuildMock());

        return repo;
    }

    private static DeploymentEnvironment Env(int id, int spaceId, bool isProtected) => new()
    {
        Id = id,
        SpaceId = spaceId,
        Name = isProtected ? $"Production-{id}" : $"Dev-{id}",
        IsProtected = isProtected
    };

    private sealed class SingleOpBinder(BoundOperation bound) : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation) => bound;
    }
}
