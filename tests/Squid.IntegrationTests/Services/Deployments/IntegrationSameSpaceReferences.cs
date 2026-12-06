using System.Text.Json;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Enums;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.LifeCycle;
using Environment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.IntegrationTests.Services.Deployments;

/// <summary>
/// Real Postgres, real DI: lifecycles, deployment accounts and certificates of space 1 may only reference environments of space 1. An
/// environment of another space or one that does not exist is refused with only the bad ids named and nothing written; a record already
/// stored with a bad reference keeps saving while the write adds none, and a record of no space is not checked.
/// </summary>
public class IntegrationSameSpaceReferences : IntegrationTestBase<IntegrationSameSpaceReferences>
{
    private const int SpaceId = 1;
    private const int OtherSpaceId = 2;

    public IntegrationSameSpaceReferences() : base("SameSpaceReferences", "squid_it_same_space_references")
    {
    }

    // Spaces are plain ids on the environment rows: the test database is emptied between tests, so no space row is relied on.
    private async Task<(int Own, int Foreign, int OtherSpace)> GivenEnvironmentsAsync() => (await AddEnvironmentAsync(SpaceId), await AddEnvironmentAsync(OtherSpaceId), OtherSpaceId);

    private async Task<int> AddEnvironmentAsync(int spaceId)
    {
        var environment = new Environment { Name = $"env-{Guid.NewGuid():N}", Slug = $"env-{Guid.NewGuid():N}", SpaceId = spaceId };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(environment);
            await unitOfWork.SaveChangesAsync();
        });

        return environment.Id;
    }

    private static string Refusal(params int[] ids) => $"Environment {string.Join(", ", ids)} not found in space {SpaceId}";

    // ── Validator over real rows ─────────────────────────────────────────────

    [Fact]
    public async Task Validator_RefusesOtherSpaceAndMissingIds_AcceptsOwnAndStoredOnes()
    {
        var (own, foreign, _) = await GivenEnvironmentsAsync();

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<ISpaceReferenceValidator>(v => v.EnsureInSpaceAsync(SpaceId, ResourceKind.Environment, [own, foreign, 987654], [], CancellationToken.None)));

        refused.Ids.ShouldBe(new[] { foreign, 987654 }.OrderBy(i => i));
        await Run<ISpaceReferenceValidator>(v => v.EnsureInSpaceAsync(SpaceId, ResourceKind.Environment, [own, foreign], [foreign], CancellationToken.None));
        await Run<ISpaceReferenceValidator>(v => v.EnsureInSpaceAsync(0, ResourceKind.Environment, [foreign], [], CancellationToken.None));
    }

    // ── Lifecycle ────────────────────────────────────────────────────────────

    private static CreateOrUpdateLifeCycleModel LifecycleModel(string name, params int[] environmentIds) => new()
    {
        Lifecycle = new LifeCycleModel { Name = name, Slug = name, SpaceId = SpaceId },
        Phases = [new LifecyclePhaseModel { Name = "only", SortOrder = 1, AutomaticDeploymentTargetIds = environmentIds.ToList() }]
    };

    private Task<int[]> LifecycleEnvironmentsAsync(int lifecycleId) => Run<SquidDbContext, int[]>(db => db.Set<LifecyclePhaseEnvironment>().AsNoTracking().Where(e => db.Set<LifecyclePhase>().Any(p => p.Id == e.PhaseId && p.LifecycleId == lifecycleId)).Select(e => e.EnvironmentId).ToArrayAsync());

    [Fact]
    public async Task Lifecycle_CreateAndUpdate_AreCheckedAgainstTheLifecycleSpace()
    {
        var (own, foreign, _) = await GivenEnvironmentsAsync();
        var refusedName = $"refused-{Guid.NewGuid():N}";

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<ILifeCycleService>(s => s.CreateLifeCycleAsync(new CreateLifeCycleCommand { LifecyclePhase = LifecycleModel(refusedName, own, foreign) }, CancellationToken.None)));
        var id = await Run<ILifeCycleService, int>(async s => (await s.CreateLifeCycleAsync(new CreateLifeCycleCommand { LifecyclePhase = LifecycleModel($"ok-{Guid.NewGuid():N}", own) }, CancellationToken.None)).Data.LifecyclePhase.Lifecycle.Id);
        var refusedUpdate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<ILifeCycleService>(s => s.UpdateLifeCycleAsync(new UpdateLifeCycleCommand { Id = id, LifecyclePhase = LifecycleModel($"upd-{Guid.NewGuid():N}", own, foreign) }, CancellationToken.None)));

        refused.Message.ShouldBe(Refusal(foreign));
        refusedUpdate.Message.ShouldBe(Refusal(foreign));
        (await Run<IRepository, bool>(r => r.QueryNoTracking<Lifecycle>(l => l.Name == refusedName).AnyAsync())).ShouldBeFalse();
        (await LifecycleEnvironmentsAsync(id)).ShouldBe([own]);
    }

    [Fact]
    public async Task Lifecycle_StoredWithAnotherSpacesEnvironment_KeepsSaving_AndInsertPhaseIsChecked()
    {
        var (own, foreign, otherSpace) = await GivenEnvironmentsAsync();
        var secondForeign = await AddEnvironmentAsync(otherSpace);
        var id = await Run<ILifeCycleService, int>(async s => (await s.CreateLifeCycleAsync(new CreateLifeCycleCommand { LifecyclePhase = LifecycleModel($"ok-{Guid.NewGuid():N}", own) }, CancellationToken.None)).Data.LifecyclePhase.Lifecycle.Id);

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var phase = await repository.QueryNoTracking<LifecyclePhase>(p => p.LifecycleId == id).SingleAsync();
            await repository.InsertAsync(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = foreign, TargetType = LifecyclePhaseEnvironmentTargetType.Optional });
            await unitOfWork.SaveChangesAsync();
        });

        await Run<ILifeCycleService>(s => s.UpdateLifeCycleAsync(new UpdateLifeCycleCommand { Id = id, LifecyclePhase = LifecycleModel($"kept-{Guid.NewGuid():N}", own, foreign) }, CancellationToken.None));
        var refusedPhase = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<ILifeCycleService>(s => s.InsertPhaseAsync(id, new LifecyclePhaseModel { Name = "second", AutomaticDeploymentTargetIds = [foreign, secondForeign] }, 2, CancellationToken.None)));

        refusedPhase.Message.ShouldBe(Refusal(secondForeign));
        (await LifecycleEnvironmentsAsync(id)).ShouldBe([own, foreign], ignoreOrder: true);
    }

    // ── Account ──────────────────────────────────────────────────────────────

    private static CreateDeploymentAccountCommand AccountCommand(string name, params int[] environmentIds) => new() { SpaceId = SpaceId, Name = name, AccountType = AccountType.Token, Credentials = JsonDocument.Parse("""{"token":"t"}""").RootElement, EnvironmentIds = environmentIds.ToList() };

    private Task<string> AccountEnvironmentsAsync(int id) => Run<IRepository, string>(r => r.QueryNoTracking<DeploymentAccount>(a => a.Id == id).Select(a => a.EnvironmentIds).SingleAsync());

    [Fact]
    public async Task Account_CreateAndUpdate_AreCheckedAgainstTheAccountSpace_AndStoredBadIdsKeepSaving()
    {
        var (own, foreign, _) = await GivenEnvironmentsAsync();
        var refusedName = $"refused-{Guid.NewGuid():N}";

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IDeploymentAccountService>(s => s.CreateAsync(AccountCommand(refusedName, foreign), CancellationToken.None)));
        var id = await Run<IDeploymentAccountService, int>(async s => (await s.CreateAsync(AccountCommand($"ok-{Guid.NewGuid():N}", own), CancellationToken.None)).DeploymentAccount.Id);
        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IDeploymentAccountService>(s => s.UpdateAsync(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, EnvironmentIds = [own, foreign] }, CancellationToken.None)));

        (await Run<IRepository, bool>(r => r.QueryNoTracking<DeploymentAccount>(a => a.Name == refusedName).AnyAsync())).ShouldBeFalse();
        (await AccountEnvironmentsAsync(id)).ShouldBe($"[{own}]");

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var account = await repository.Query<DeploymentAccount>(a => a.Id == id).SingleAsync();
            account.EnvironmentIds = $"[{own},{foreign}]";
            await unitOfWork.SaveChangesAsync();
        });

        await Run<IDeploymentAccountService>(s => s.UpdateAsync(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, Name = "renamed", EnvironmentIds = [own, foreign] }, CancellationToken.None));

        (await AccountEnvironmentsAsync(id)).ShouldBe($"[{own},{foreign}]");
    }

    // ── Certificate ──────────────────────────────────────────────────────────

    private Task<string> CertificateEnvironmentsAsync(int id) => Run<IRepository, string>(r => r.QueryNoTracking<Certificate>(c => c.Id == id).Select(c => c.EnvironmentIds).SingleAsync());

    [Fact]
    public async Task Certificate_CreateAndUpdate_AreCheckedAgainstTheCertificateSpace_AndStoredBadIdsKeepSaving()
    {
        var (own, foreign, _) = await GivenEnvironmentsAsync();
        var refusedName = $"refused-{Guid.NewGuid():N}";

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<ICertificateService>(s => s.CreateCertificateAsync(new CreateCertificateCommand { SpaceId = SpaceId, Name = refusedName, ValidityDays = 30, EnvironmentIds = [foreign] }, CancellationToken.None)));
        var id = await Run<ICertificateService, int>(async s => (await s.CreateCertificateAsync(new CreateCertificateCommand { SpaceId = SpaceId, Name = $"ok-{Guid.NewGuid():N}", ValidityDays = 30, EnvironmentIds = [own] }, CancellationToken.None)).Data.Id);
        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<ICertificateService>(s => s.UpdateCertificateAsync(new UpdateCertificateCommand { Id = id, Name = "n", EnvironmentIds = [own, foreign] }, CancellationToken.None)));

        (await Run<IRepository, bool>(r => r.QueryNoTracking<Certificate>(c => c.Name == refusedName).AnyAsync())).ShouldBeFalse();
        (await CertificateEnvironmentsAsync(id)).ShouldBe($"[{own}]");

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var certificate = await repository.Query<Certificate>(c => c.Id == id).SingleAsync();
            certificate.EnvironmentIds = $"[{own},{foreign}]";
            await unitOfWork.SaveChangesAsync();
        });

        await Run<ICertificateService>(s => s.UpdateCertificateAsync(new UpdateCertificateCommand { Id = id, Name = "renamed", EnvironmentIds = [own, foreign] }, CancellationToken.None));

        (await CertificateEnvironmentsAsync(id)).ShouldBe($"[{own},{foreign}]");
    }
}
