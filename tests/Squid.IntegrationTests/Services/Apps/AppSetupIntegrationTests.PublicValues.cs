using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Plans;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Apps;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Plans;
using Squid.Message.Requests.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>
/// Values a build would make public: nobody but a person confirms one that looks private, whichever way a version is published, and what they confirmed is there exactly when the publish or the run it was given with is.
/// Real PostgreSQL, permissions, plans and approvals; nothing is built or deployed.
/// </summary>
public partial class AppSetupIntegrationTests
{
    private const string SitePackage = "Acme.Site";
    private const string PrivateValue = "sk_live_n0body_may_read_this";
    private const string PrivateName = "VITE_STRIPE_KEY";

    private static readonly JsonSerializerOptions WebJson = new(JsonSerializerDefaults.Web);

    private static byte[] Site(string content = "one", string value = PrivateValue) => Zip(("package.json", """{"name":"shop","scripts":{"build":"vite build"},"devDependencies":{"vite":"^7.0.0"}}"""), ("package-lock.json", """{"name":"shop","lockfileVersion":3,"packages":{}}"""), ("index.html", content), (".env", $"{PrivateName}={value}\nVITE_TITLE=Shop\n"));

    private async Task<World> SetUpWithSiteAsync()
    {
        var world = await SetUpAsync();

        await PushAsync(world.SpaceId, SitePackage, "1.0.0", Site());

        return world;
    }

    private async Task<string> ShaOfAsync(string version = "1.0.0") => (await ReadAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == SitePackage && p.Version == version).SingleAsync())).Sha256;

    private Task<AppSetupDto> StartSiteAsync(World world, Person person = null, string sha256 = null, string version = "1.0.0") => StartAsync(world, person, c =>
    {
        (c.PackageId, c.Version, c.PackageSha256) = (SitePackage, version, sha256);
        if (sha256 != null) c.ConfirmedPublicNames = [PrivateName];
    });

    private Task<PublishAppResponseData> PublishSiteAsync(World world, Person person = null, string sha256 = null, string version = "1.0.0", int? projectId = null) => AsAsync(person ?? world.Owner, async mediator =>
        (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, Name = "Shop", MachineId = world.MachineId, PackageId = SitePackage, Version = version, PackageSha256 = sha256, ConfirmedPublicNames = sha256 == null ? [] : [PrivateName] })).Data);

    private Task<int> ConfirmationsAsync() => ReadAsync(r => r.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM public_value_confirmation").SingleAsync());

    private Task<int> ConfirmationEventsAsync() => ReadAsync(r => r.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM event e WHERE to_jsonb(e)::text LIKE '%PublicValueConfirmation%'").SingleAsync());

    [Fact]
    public async Task ARun_IsMadeOnlyWithThePersonsWord_WhichIsStoredWithIt_AndFoundWhenItPublishes()
    {
        var world = await SetUpWithSiteAsync();

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => StartSiteAsync(world))).Values.Single().Name.ShouldBe(PrivateName);
        (await CountAsync<Squid.Core.Persistence.Entities.Apps.AppSetupRun>()).ShouldBe(0, "a run goes on without the person, so it could not ask");

        var run = await StartSiteAsync(world, sha256: await ShaOfAsync());

        (await ConfirmationsAsync(), await ConfirmationEventsAsync()).ShouldBe((1, 1));

        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, state.Run.ResultDetail);
        (await ReadAsync(r => r.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM event e WHERE to_jsonb(e)::text LIKE {"%" + PrivateValue + "%"}").SingleAsync())).ShouldBe(0);
        (await ReadAsync(r => r.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM builtin_package e WHERE to_jsonb(e)::text LIKE {"%" + PrivateValue + "%"}").SingleAsync())).ShouldBe(0);
    }

    // The run asks again what the person said. It never takes the word of whoever started it for more than what was stored.
    [Fact]
    public async Task AConfirmationThatIsGone_WhenTheRunPublishes_EndsTheRun()
    {
        var world = await SetUpWithSiteAsync();
        var run = await StartSiteAsync(world, sha256: await ShaOfAsync());

        await SqlAsync($"DELETE FROM public_value_confirmation");
        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        (state.Run.Status, state.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.PublicValuesNotConfirmed));
        state.Run.ResultDetail.ShouldContain(PrivateName);
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    }

    [Fact]
    public async Task ARunThatIsNotMade_LeavesNoConfirmation()
    {
        var world = await SetUpWithSiteAsync();
        await StartSiteAsync(world, sha256: await ShaOfAsync());
        await SqlAsync($"DELETE FROM public_value_confirmation");

        await Should.ThrowAsync<AppSetupInProgressException>(async () => await StartSiteAsync(world, sha256: await ShaOfAsync()));

        (await ConfirmationsAsync()).ShouldBe(0);
    }

    // An API key is what a script or an agent has. It may publish, but it cannot say that a secret may be public.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnApiKey_CannotConfirm_ButPublishesWhatAPersonConfirmed(bool withRun)
    {
        var world = await SetUpWithSiteAsync();
        var key = await WithKeyAsync(world.Owner);
        var sha256 = await ShaOfAsync();

        Func<string, Person, Task> publish = withRun ? (sha, who) => StartSiteAsync(world, who, sha) : (sha, who) => PublishSiteAsync(world, who, sha);

        (await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => publish(sha256, key))).Message.ShouldContain(PublicValuesNotConfirmedException.OnlyAPerson);
        (await ConfirmationsAsync(), (await MadeAsync()).Projects).ShouldBe((0, 0));

        var published = await PublishSiteAsync(world, sha256: sha256);
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", Site("two"));

        (await PublishSiteAsync(world, key, version: "1.0.1", projectId: published.ProjectId)).ReleaseId.ShouldNotBe(published.ReleaseId, "the value is the same, so nothing is asked again");
        (await ConfirmationsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task ANewValue_IsAskedAbout_AlsoWhenItComesWithTheSameVersion()
    {
        var world = await SetUpWithSiteAsync();
        var published = await PublishSiteAsync(world, sha256: await ShaOfAsync());

        await PushAsync(world.SpaceId, SitePackage, "1.0.1", Site());
        var before = await ShaOfAsync("1.0.1");
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", Site(value: PrivateValue + "2"), replace: true);

        await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => PublishSiteAsync(world, version: "1.0.1", projectId: published.ProjectId));
        await Should.ThrowAsync<PublishPackageReplacedException>(() => PublishSiteAsync(world, sha256: before, version: "1.0.1", projectId: published.ProjectId));
        (await ConfirmationsAsync()).ShouldBe(1);

        await PublishSiteAsync(world, sha256: await ShaOfAsync("1.0.1"), version: "1.0.1", projectId: published.ProjectId);
        (await ConfirmationsAsync()).ShouldBe(2);
    }

    [Fact]
    public async Task SomebodyWhoMayNotPublish_ConfirmsNothing()
    {
        var world = await SetUpWithSiteAsync();
        var reader = await AddPersonAsync(world.SpaceId, WhatAPublisherHolds.Except([Permission.ReleaseCreate]));
        var sha256 = await ShaOfAsync();

        await Should.ThrowAsync<PermissionDeniedException>(() => PublishSiteAsync(world, reader, sha256));
        await Should.ThrowAsync<PermissionDeniedException>(() => StartSiteAsync(world, reader, sha256));

        (await ConfirmationsAsync()).ShouldBe(0);
    }

    // Everything a publish writes before its deployment is one transaction, and the confirmation is part of it.
    [Fact]
    public async Task APublishThatIsRefusedAfterwards_LeavesNoConfirmation()
    {
        var world = await SetUpWithSiteAsync();
        var sha256 = await ShaOfAsync();

        await SqlAsync($"ALTER TABLE release ADD CONSTRAINT no_release_in_this_test CHECK (false) NOT VALID");

        try
        {
            await Should.ThrowAsync<DbUpdateException>(() => PublishSiteAsync(world, sha256: sha256));
        }
        finally
        {
            await SqlAsync($"ALTER TABLE release DROP CONSTRAINT no_release_in_this_test");
        }

        (await ConfirmationsAsync(), await ConfirmationEventsAsync(), (await MadeAsync()).Projects).ShouldBe((0, 0, 0));
    }

    [Fact]
    public async Task WhenTheConfirmationsCannotBeRead_NothingIsPublished()
    {
        var world = await SetUpWithSiteAsync();
        var sha256 = await ShaOfAsync();

        await SqlAsync($"ALTER TABLE public_value_confirmation RENAME TO public_value_confirmation_gone");

        try
        {
            await Should.ThrowAsync<Npgsql.PostgresException>(() => PublishSiteAsync(world, sha256: sha256));
        }
        finally
        {
            await SqlAsync($"ALTER TABLE public_value_confirmation_gone RENAME TO public_value_confirmation");
        }

        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0));
    }

    // An older server knows neither the record nor the table: it leaves both as they were.
    [Theory]
    [InlineData("stored by an older server")]
    [InlineData("replaced by an older server")]
    public async Task WhatAnOlderServerStored_IsUploadedAgain_AndThenKnown(string how)
    {
        var world = await SetUpWithSiteAsync();

        if (how.StartsWith("stored")) await SqlAsync($"UPDATE builtin_package SET public_values = NULL WHERE package_id = {SitePackage}");
        else await SqlAsync($"UPDATE builtin_package SET public_values = jsonb_set(public_values, ARRAY['sha256'], '\"0000\"') WHERE package_id = {SitePackage}");

        await SqlAsync($"UPDATE builtin_package SET facts = facts #- '{{values,package.scripts}}' WHERE package_id = {SitePackage}");

        (await Should.ThrowAsync<RecipeInputInvalidException>(async () => await PublishSiteAsync(world, sha256: await ShaOfAsync()))).Message.ShouldContain("Upload the same files again");

        await Run<Squid.Core.Services.Packages.BuiltIn.IBuiltInPackagePushService, Squid.Message.Commands.BuiltInPackages.PushBuiltInPackageResponseData>(push => push.PushAsync(new() { SpaceId = world.SpaceId, FileName = $"{SitePackage}.zip", PackageId = SitePackage, Content = new MemoryStream(Site()) }, CancellationToken.None));

        (await CountAsync<BuiltInPackage>()).ShouldBe(4, "the same files make no new version");
        PackageFactsJson.Deserialize((await ReadAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == SitePackage).SingleAsync())).Facts).Get(PackageFactKeys.PackageScripts).ShouldBe(PackageFactKeys.NoPackageScripts, "the facts are stored anew as a whole");
        await PublishSiteAsync(world, sha256: await ShaOfAsync());
        (await ConfirmationsAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task WhatWasConfirmed_IsForgottenWithThePackagesLastVersion()
    {
        var world = await SetUpWithSiteAsync();
        var published = await PublishSiteAsync(world, sha256: await ShaOfAsync());
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", Site("two"));
        await SqlAsync($"DELETE FROM release_selected_package");

        published.ShouldNotBeNull();

        await DeleteVersionAsync("1.0.0");
        (await ConfirmationsAsync()).ShouldBe(1, "a version is left");

        await DeleteVersionAsync("1.0.1");
        (await ConfirmationsAsync()).ShouldBe(0);
    }

    private async Task DeleteVersionAsync(string version)
    {
        var package = await ReadAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.PackageId == SitePackage && p.Version == version).SingleAsync());

        (await Run<IBuiltInPackageRemover, bool>(remover => remover.DeleteIfUnusedAsync(package.Id, CancellationToken.None))).ShouldBeTrue();
    }

    // ── By a plan ─────────────────────────────────────────

    // An agent works with a person's key. It is told what it would make public, cannot say yes itself, and goes on once the person approved exactly this plan.
    [Theory]
    [InlineData(CallerOrigin.Mcp)]
    [InlineData(CallerOrigin.Assistant)]
    public async Task AnAgentsPlan_PublishesOnlyAfterThePersonApprovedIt(CallerOrigin entry)
    {
        var world = await SetUpWithSiteAsync();
        var agent = await WithKeyAsync(world.Owner);
        var publish = new PublishPackageCommand { SpaceId = world.SpaceId, PackageId = SitePackage, Version = "1.0.0", EnvironmentId = world.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" }, ProjectName = "Shop" };

        var unnamed = (await PreviewPlanAsync(world, agent, entry, publish)).Operations.Single();
        unnamed.Blockers.Select(b => b.Code).ShouldBe([PlanIssueCodes.PublicValuesNotConfirmed]);
        unnamed.Blockers.Single().Message.ShouldContain(PrivateName);

        (publish.PackageSha256, publish.ConfirmedPublicNames) = (await ShaOfAsync(), [PrivateName]);

        var plan = await PreviewPlanAsync(world, agent, entry, publish);
        plan.Token.ShouldNotBeNull(string.Join("; ", plan.Operations.SelectMany(o => o.Blockers).Select(b => $"{b.Code}: {b.Message}")));
        plan.RequiresConfirmation.ShouldBeTrue();
        plan.Operations.Single().Details[0].ShouldContain(PrivateName);
        JsonSerializer.Serialize(plan, WebJson).ShouldNotContain(PrivateValue);

        var refused = await Should.ThrowAsync<PlanConfirmationRequiredException>(() => ApplyPlanAsync(world, agent, entry, plan, publish));
        refused.Confirmation.OnlyInSquid.ShouldBeTrue();
        await Should.ThrowAsync<PlanConfirmationRequiredException>(() => ApplyPlanAsync(world, agent, entry, plan, publish, refused.Confirmation.PlanId));
        (await ConfirmationsAsync(), (await MadeAsync()).Projects).ShouldBe((0, 0));

        await AsAsync(world.Owner, mediator => mediator.SendAsync<ApprovePlanCommand, ApprovePlanResponse>(new ApprovePlanCommand { PlanId = refused.Confirmation.PlanId }));

        (await ApplyPlanAsync(world, agent, entry, plan, publish)).Status.ShouldBe(PlanApplyStatus.Applied);
        (await ConfirmationsAsync(), (await MadeAsync()).Releases).ShouldBe((1, 1));
    }

    private Task<PlanDto> PreviewPlanAsync(World world, Person person, CallerOrigin entry, PublishPackageCommand publish) => PreviewPlanAsync(world, person, entry, OperationOf(publish));

    private Task<PlanDto> PreviewPlanAsync(World world, Person person, CallerOrigin entry, PlanOperationDto operation) => AsAsync(person, async mediator =>
        (await mediator.RequestAsync<CreatePlanRequest, CreatePlanResponse>(new CreatePlanRequest { SpaceId = world.SpaceId, Operations = [operation] })).Data, http => http.Features.Set<IAiAgentEntryFeature>(new AiAgentEntryFeature(entry)));

    private Task<ApplyPlanResultDto> ApplyPlanAsync(World world, Person person, CallerOrigin entry, PlanDto plan, PublishPackageCommand publish, string confirmedPlanId = null) => AsAsync(person, async mediator =>
        (await mediator.SendAsync<ApplyPlanCommand, ApplyPlanResponse>(new ApplyPlanCommand { SpaceId = world.SpaceId, Token = plan.Token, Operations = [OperationOf(publish)], ConfirmedPlanId = confirmedPlanId, ConfirmationMethod = confirmedPlanId == null ? null : "elicitation" })).Data, http =>
    {
        http.Features.Set<IAiAgentEntryFeature>(new AiAgentEntryFeature(entry));
        http.Request.Headers["Idempotency-Key"] = McpIdempotencyKeys.DefaultFor(plan.Token);
    });

    private static PlanOperationDto OperationOf(PublishPackageCommand publish) => new() { Ref = "publish", OperationId = "BuiltInPackage_Publish", Body = JsonSerializer.SerializeToElement(publish, WebJson) };

    private static PlanOperationDto OperationOf(CreateReleaseCommand release) => new() { Ref = "release", OperationId = "Release_Create", Body = JsonSerializer.SerializeToElement(release, WebJson) };

    // The API host, which knows the operations and the assistant's list of them, is not here.
    private static void RegisterPlans(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-app-setups-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
        builder.RegisterType<PublishBinder>().As<IOperationBinder>().SingleInstance();
        builder.RegisterInstance(Squid.Core.Services.Assistant.Writes.AssistantWritePolicy.Allowing(["BuiltInPackage_Publish", "Release_Create"])).As<Squid.Core.Services.Assistant.Writes.IAssistantWritePolicy>();
    }

    private sealed class PublishBinder : IOperationBinder
    {
        public BoundOperation Bind(PlanOperationDto operation) => operation.OperationId == "Release_Create"
            ? new(operation.Body!.Value.Deserialize<CreateReleaseCommand>(WebJson), "POST", typeof(CreateReleaseResponse), [], [])
            : new(operation.Body!.Value.Deserialize<PublishPackageCommand>(WebJson), "POST", typeof(PublishPackageResponse), [], []);
    }
}
