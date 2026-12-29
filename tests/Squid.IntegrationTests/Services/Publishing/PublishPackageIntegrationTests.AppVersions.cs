using Microsoft.EntityFrameworkCore;
using Mediator.Net;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Services.Publishing;
using Squid.IntegrationTests.Helpers;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Requests.Apps;
using VariableEntity = Squid.Core.Persistence.Entities.Deployments.Variable;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>New versions of an app's own package (<see cref="IAppVersionService"/>) by people who may change the app but hold nothing on the space's packages: the real pipeline, schema and store.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string UsedElsewhereSentence = "The package of Shop is also used elsewhere, so somebody who may edit packages has to upload it.";
    private const string NoSinglePackageSentence = "Shop has no single package of its own, so somebody who may edit packages has to upload it.";

    private sealed record AppWorld(ScopeWorld Scope, int ProjectId, int Editor, int FeedId)
    {
        public int SpaceId => Scope.Space.SpaceId;
    }

    /// <summary>Counts what was read of an upload.</summary>
    private sealed class WatchedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public bool WasRead { get; private set; }

        public override int Read(Span<byte> buffer) { WasRead = true; return base.Read(buffer); }

        public override int Read(byte[] buffer, int offset, int count) { WasRead = true; return base.Read(buffer, offset, count); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) { WasRead = true; return base.ReadAsync(buffer, cancellationToken); }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) { WasRead = true; return base.ReadAsync(buffer, offset, count, cancellationToken); }
    }

    [Fact]
    public async Task WhoMayChangeAnApp_UploadsItsNextVersion_AndPublishesIt()
    {
        var world = await SetUpAppAsync();

        (await MayAsync(world.Editor, Permission.FeedEdit, world.ProjectId)).ShouldBeFalse("the test is about somebody who may not edit packages");

        var pushed = await UploadAsync(world, "2.0.0");

        pushed.ShouldSatisfyAllConditions(p => p.Package.PackageId.ShouldBe(PackageId), p => p.Package.Version.ShouldBe("2.0.0"), p => p.Deduplicated.ShouldBeFalse());
        (await RowAsync(world, "2.0.0")).ShouldSatisfyAllConditions(r => r.Source.ShouldBe("app"), r => r.PublishedBy.ShouldBe(world.Editor), r => r.SpaceId.ShouldBe(world.SpaceId));

        var published = await SendAsAsync<PublishAppCommand, PublishAppResponse>(world.Editor, new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, PackageId = PackageId, Version = "2.0.0" });
        published.Data.ProjectId.ShouldBe(world.ProjectId);
    }

    [Fact]
    public async Task AVersionThatIsThere_IsNeverOverwritten_AndTheSameFileIsAnsweredWithIt()
    {
        var world = await SetUpAppAsync();
        await UploadAsync(world, "2.0.0", "first");
        var before = await RowAsync(world, "2.0.0");

        await Should.ThrowAsync<PackageVersionAlreadyExistsException>(() => UploadAsync(world, "2.0.0", "second"));
        (await UploadAsync(world, "2.0.0", "first")).Deduplicated.ShouldBeTrue();

        (await RowAsync(world, "2.0.0")).ShouldSatisfyAllConditions(r => r.Sha256.ShouldBe(before.Sha256), r => r.PublishedDate.ShouldBe(before.PublishedDate));
    }

    [Fact]
    public async Task TwoUploadsOfOneVersionAtOnce_StoreOneOfThem()
    {
        var world = await SetUpAppAsync();

        var outcomes = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => Record.ExceptionAsync(() => UploadAsync(world, "2.0.0", $"file {i}"))));

        outcomes.Count(o => o == null).ShouldBe(1);
        outcomes.Where(o => o != null).ShouldAllBe(o => o is PackageVersionAlreadyExistsException);
        (await QueryAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.FeedId == world.FeedId && p.Version == "2.0.0").CountAsync())).ShouldBe(1);
    }

    [Fact]
    public async Task WhoMayNotChangeTheApp_IsRefusedBothRequests_AndIsToldNeitherReason()
    {
        var world = await SetUpAppAsync();
        await UploadAsync(world, "2.0.0");
        var viewer = await AddPersonAsync(world.SpaceId, world.ProjectId, BuiltInRoles.ProjectViewer);
        var elsewhere = await AddPersonAsync(world.SpaceId, world.Scope.OtherProjectId, BuiltInRoles.ProjectOwner);

        foreach (var person in new[] { viewer, elsewhere })
        {
            await Should.ThrowAsync<PermissionDeniedException>(() => UploadAsync(world with { Editor = person }, "2.0.1"));
            await Should.ThrowAsync<PermissionDeniedException>(() => TakeBackAsync(world with { Editor = person }, "2.0.0"));
        }

        await ShouldSayAsync(world with { Editor = viewer }, canUpload: false, refusal: null);

        await AddOtherProjectAsync(world, new Elsewhere());
        await ShouldSayAsync(world with { Editor = viewer }, canUpload: false, refusal: null);
        await ShouldSayAsync(world, canUpload: false, AppUploadRefusals.UsedElsewhere);
    }

    [Fact]
    public async Task WhatIsNoApp_HasNoVersionsToUpload()
    {
        var world = await SetUpAppAsync();

        var other = world with { ProjectId = world.Scope.OtherProjectId, Editor = await AddPersonAsync(world.SpaceId, world.Scope.OtherProjectId, BuiltInRoles.ProjectOwner) };

        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => UploadAsync(other, "2.0.0"));
        await Should.ThrowAsync<DeploymentEntityNotFoundException>(() => TakeBackAsync(other, "1.0.0"));
    }

    // ── The app's own package ──

    [Theory]
    [InlineData("two packages")]
    [InlineData("a variable")]
    [InlineData("another package than the app is known by")]
    [InlineData("another feed")]
    [InlineData("no step of publishing's")]
    public async Task AnAppWithoutExactlyOnePackageOfItsOwn_IsRefused(string what)
    {
        var world = await SetUpAppAsync();
        var processId = (await ProjectAsync(world.ProjectId)).DeploymentProcessId;

        await (what switch
        {
            "two packages" => AddStepAsync(processId, new Elsewhere { PackageId = "Acme.Api" }, world.FeedId, owned: true),
            "a variable" => ChangeOwnPropertyAsync(world, SpecialVariables.Action.PackageId, "#{Package}"),
            "another package than the app is known by" => ChangeOwnPropertyAsync(world, SpecialVariables.Action.PackageId, "Acme.Api"),
            "another feed" => ChangeOwnPropertyAsync(world, SpecialVariables.Action.PackageFeedId, "999999"),
            _ => Run<IRepository>(r => r.ExecuteDeleteAsync<DeploymentStepProperty>(p => p.PropertyName == PublishedProjectMarker.OwnedStepProperty))
        });

        await ShouldBeRefusedAsync(world, AppUploadRefusals.NoSinglePackage, NoSinglePackageSentence);
    }

    [Theory]
    [InlineData("a step somebody added, with another package")]
    [InlineData("a step somebody added, with the same package")]
    [InlineData("the id in other letters")]
    public async Task WhatElseTheAppItselfDoes_DoesNotMatter(string what)
    {
        var world = await SetUpAppAsync();
        var processId = (await ProjectAsync(world.ProjectId)).DeploymentProcessId;

        await (what switch
        {
            "a step somebody added, with another package" => AddStepAsync(processId, new Elsewhere { PackageId = "Acme.Api" }, world.FeedId),
            "a step somebody added, with the same package" => AddStepAsync(processId, new Elsewhere(), world.FeedId),
            _ => ChangeOwnPropertyAsync(world, SpecialVariables.Action.PackageId, PackageId.ToUpperInvariant())
        });

        await ShouldSayAsync(world, canUpload: true, refusal: null);
        (await UploadAsync(world, "2.0.0")).Package.PackageId.ShouldBe(PackageId, StringCompareShould.IgnoreCase);
    }

    // ── Used elsewhere ──

    /// <summary>One more project of the space, and how it names the package.</summary>
    private sealed record Elsewhere
    {
        public string PackageId { get; init; } = PublishPackageIntegrationTests.PackageId;
        public string Feed { get; init; }
        public string Containers { get; init; }
        public string Json { get; init; } = "{}";
        public string Value { get; init; }
        public string Kind { get; init; } = "step";
    }

    [Theory]
    [InlineData("step")]
    [InlineData("other letters")]
    [InlineData("disabled")]
    [InlineData("channel")]
    [InlineData("runbook")]
    [InlineData("container")]
    [InlineData("container, feed as text")]
    [InlineData("marker")]
    [InlineData("private")]
    [InlineData("variable")]
    [InlineData("variable, one environment")]
    [InlineData("variable, library set")]
    [InlineData("variable, part of the id")]
    public async Task APackageAnotherProjectUses_IsRefused_WithTheSameWordsWhereverItIsUsed(string kind)
    {
        var world = await SetUpAppAsync();

        await AddOtherProjectAsync(world, UseOf(kind));

        await ShouldBeRefusedAsync(world, AppUploadRefusals.UsedElsewhere, UsedElsewhereSentence);
    }

    private static Elsewhere UseOf(string kind) => kind switch
    {
        "other letters" => new() { PackageId = PackageId.ToUpperInvariant() },
        "container" => new() { PackageId = null, Containers = """[{"Name":"web","PackageId":"acme.web","FeedId":{feed}}]""" },
        "container, feed as text" => new() { PackageId = null, Containers = """[{"Name":"web","PackageId":"Acme.Web","FeedId":"{feed}"}]""" },
        "marker" => new() { PackageId = null, Json = new PublishedProjectMarker("acme.web", "docker-app", "x").ToJson() },
        "variable, part of the id" => new() { PackageId = "Acme.#{Package}", Value = "Web", Kind = "variable" },
        _ when kind.StartsWith("variable") => new() { PackageId = "#{Package}", Value = PackageId, Kind = kind },
        _ => new() { Kind = kind }
    };

    [Theory]
    [InlineData("another feed")]
    [InlineData("a longer id")]
    [InlineData("a marker of a longer id")]
    [InlineData("a variable with another value")]
    [InlineData("a variable nobody defined")]
    [InlineData("a sensitive variable")]
    [InlineData("a prompted variable")]
    [InlineData("a variable of a variable")]
    [InlineData("another space")]
    public async Task WhatDoesNotNameThePackage_DoesNotStandInTheWay(string what)
    {
        var world = await SetUpAppAsync();
        var other = what switch
        {
            "another feed" => new Elsewhere { Feed = "999999" },
            "a longer id" => new Elsewhere { PackageId = "Acme.Web.Extra" },
            "a marker of a longer id" => new Elsewhere { PackageId = null, Json = new PublishedProjectMarker("Acme.Web.Extra", "docker-app", "x").ToJson() },
            "a variable with another value" => new Elsewhere { PackageId = "#{Package}", Value = "Acme", Kind = "variable" },
            "a variable nobody defined" => new Elsewhere { PackageId = "#{Package}" },
            "a sensitive variable" => new Elsewhere { PackageId = "#{Package}", Value = PackageId, Kind = "sensitive" },
            "a prompted variable" => new Elsewhere { PackageId = "#{Package}", Kind = "prompted" },
            "a variable of a variable" => new Elsewhere { PackageId = "#{Package}", Value = "#{Other}", Kind = "variable" },
            _ => new Elsewhere { Json = new PublishedProjectMarker(PackageId, "docker-app", "x").ToJson() }
        };

        await AddOtherProjectAsync(world, other, what == "another space" ? world.SpaceId + 1000 : null);

        await ShouldSayAsync(world, canUpload: true, refusal: null);
        (await UploadAsync(world, "2.0.0")).Package.Version.ShouldBe("2.0.0");
    }

    // The feed, the app's own steps, other apps, other steps; and three for variables, only where another project names a package by one.
    [Theory]
    [InlineData(false, 4, 20)]
    [InlineData(true, 7, 23)]
    public async Task WhetherAVersionCanBeUploaded_TakesAsManyQueries_HoweverManyProjectsThereAre(bool variables, int expected, int wholeAnswer)
    {
        var world = await SetUpAppAsync();
        var project = await ProjectAsync(world.ProjectId);

        await AddOtherProjectsAsync(1);
        (await CountQueriesAsync(), await CountQueriesOfTheAnswerAsync(world.Editor)).ShouldBe((expected, wholeAnswer));

        await AddOtherProjectsAsync(12);
        (await CountQueriesAsync(), await CountQueriesOfTheAnswerAsync(world.Editor)).ShouldBe((expected, wholeAnswer));

        async Task AddOtherProjectsAsync(int count)
        {
            for (var i = 0; i < count; i++) await AddOtherProjectAsync(world, new Elsewhere { PackageId = variables ? "#{Package}" : "Acme.Web.Extra", Value = "Acme", Kind = i % 2 == 0 ? "variable" : "variable, library set" });
        }

        async Task<int> CountQueriesAsync()
        {
            var capture = new SqlCapture();

            await Run<IAppPackageGuard>(async guard => (await guard.FindRefusalAsync(project, CancellationToken.None)).ShouldBeNull(), capture.Registration(await ConnectionStringAsync()));

            return capture.Commands.Count;
        }

        async Task<int> CountQueriesOfTheAnswerAsync(int userId)
        {
            var capture = new SqlCapture();
            var connection = await ConnectionStringAsync();

            await Run<IMediator>(mediator => mediator.RequestAsync<GetAppRequest, GetAppResponse>(new GetAppRequest { SpaceId = world.SpaceId, ProjectId = world.ProjectId }), builder => { capture.Registration(connection)(builder); builder.RegisterInstance<ICurrentUser>(new Publisher(userId)).SingleInstance(); });

            return capture.Commands.Count;
        }
    }

    // ── Taking back ──

    [Fact]
    public async Task TheVersionJustUploaded_CanBeTakenBack_FileAndAll()
    {
        var world = await SetUpAppAsync();
        await UploadAsync(world, "2.0.0");
        var files = StoredFiles();

        (await TakeBackAsync(world, "2.0.0")).Deleted.ShouldBeTrue();

        (await RowAsync(world, "2.0.0")).ShouldBeNull();
        StoredFiles().ShouldBe(files - 1);
        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => TakeBackAsync(world, "2.0.0"));
    }

    // It adds nothing to the package, so what happened elsewhere meanwhile is no reason to leave it behind.
    [Fact]
    public async Task TheVersionJustUploaded_CanBeTakenBack_WhenThePackageIsUsedElsewhereMeanwhile()
    {
        var world = await SetUpAppAsync();
        await UploadAsync(world, "2.0.0");
        await AddOtherProjectAsync(world, new Elsewhere());

        (await TakeBackAsync(world, "2.0.0")).Deleted.ShouldBeTrue();
    }

    [Theory]
    [InlineData("somebody else")]
    [InlineData("over an hour ago")]
    [InlineData("a newer one is there")]
    [InlineData("not uploaded through the app")]
    [InlineData("content written back into an old version")]
    public async Task AnyOtherVersion_IsKept(string what)
    {
        var world = await SetUpAppAsync();
        await UploadAsync(world, "2.0.0");
        var asking = world;

        switch (what)
        {
            case "somebody else": asking = world with { Editor = await AddPersonAsync(world.SpaceId, world.ProjectId, BuiltInRoles.ProjectOwner) }; break;
            case "over an hour ago":
                await Run<IRepository>(repository => repository.ExecuteUpdateAsync<BuiltInPackage>(p => p.FeedId == world.FeedId, p => p.SetProperty(r => r.PublishedDate, DateTimeOffset.UtcNow.AddHours(-2)), CancellationToken.None));
                await ChangeRowAsync(p => p.SetProperty(r => r.PublishedDate, DateTimeOffset.UtcNow.AddMinutes(-61)));
                break;
            case "a newer one is there": await UploadAsync(world, "1.5.0", "a lower number, uploaded later"); break;
            case "not uploaded through the app": await ChangeRowAsync(p => p.SetProperty(r => r.Source, "api")); break;
            default:
                await ChangeRowAsync(p => p.SetProperty(r => r.BlobDeletedDate, DateTimeOffset.UtcNow));
                (await UploadAsync(world, "2.0.0")).Restored.ShouldBeTrue();
                break;
        }

        var refused = await Should.ThrowAsync<AppVersionNotDeletableException>(() => TakeBackAsync(asking, "2.0.0"));

        refused.Message.ShouldBe("Version 2.0.0 of Shop cannot be deleted here: only the newest version can, by the person who uploaded it here within the last hour.");
        (await RowAsync(world, "2.0.0")).ShouldNotBeNull();

        Task ChangeRowAsync(System.Linq.Expressions.Expression<Func<Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<BuiltInPackage>, Microsoft.EntityFrameworkCore.Query.SetPropertyCalls<BuiltInPackage>>> change)
        {
            return Run<IRepository>(repository => repository.ExecuteUpdateAsync(p => p.FeedId == world.FeedId && p.Version == "2.0.0", change, CancellationToken.None));
        }
    }

    [Fact]
    public async Task AVersionAReleaseUses_IsKept_AndTheAnswerSaysSo()
    {
        var world = await SetUpAppAsync();
        await UploadAsync(world, "2.0.0");
        await SendAsAsync<PublishAppCommand, PublishAppResponse>(world.Editor, new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, PackageId = PackageId, Version = "2.0.0" });

        await Should.ThrowAsync<PackageVersionInUseException>(() => TakeBackAsync(world, "2.0.0"));

        (await RowAsync(world, "2.0.0")).ShouldNotBeNull();
    }

    // The conditions are part of the DELETE: what was true when it was read does not count.
    [Fact]
    public async Task TheRowItselfIsAsked_NotWhatWasReadBefore()
    {
        var world = await SetUpAppAsync();
        await UploadAsync(world, "2.0.0");
        var read = await RowAsync(world, "2.0.0");
        await SendAsAsync<PublishAppCommand, PublishAppResponse>(world.Editor, new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, PackageId = PackageId, Version = "2.0.0" });

        (await Run<IBuiltInPackageDeletionService, bool>(deletion => deletion.TryDeleteAppVersionAsync(read, world.Editor, DateTimeOffset.UtcNow.AddHours(-1), CancellationToken.None))).ShouldBeFalse();

        (await RowAsync(world, "2.0.0")).ShouldNotBeNull();
    }

    // ── World ──

    private async Task<AppWorld> SetUpAppAsync()
    {
        var scope = await SetUpAppsAsync();
        var app = await PublishNewAppAsync(scope, await AddPublisherAsync(scope, "unrestricted"));
        var feedId = await QueryAsync(r => r.QueryNoTracking<ExternalFeed>(f => f.SpaceId == scope.Space.SpaceId && f.FeedType == BuiltInFeed.FeedType).Select(f => f.Id).SingleAsync());

        return new AppWorld(scope, app.ProjectId, await AddPersonAsync(scope.Space.SpaceId, app.ProjectId, BuiltInRoles.ProjectOwner), feedId);
    }

    /// <summary>Somebody with this role on one project, in person, and nothing else.</summary>
    private async Task<int> AddPersonAsync(int spaceId, int projectId, BuiltInRoleDefinition builtIn)
    {
        var userId = await AddAccountAsync();
        var roleId = await QueryAsync(r => r.QueryNoTracking<UserRole>(role => role.Name == builtIn.Name).Select(role => role.Id).SingleAsync());

        await Run<IScopedUserRoleDataProvider>(async roles =>
        {
            var held = new ScopedUserRole { UserId = userId, UserRoleId = roleId, SpaceId = spaceId };
            await roles.AddAsync(held);
            await roles.SetProjectScopeAsync(held.Id, [projectId]);
        });

        return userId;
    }

    private async Task<PushBuiltInPackageResponseData> UploadAsync(AppWorld world, string version, string content = "new", Stream stream = null)
    {
        var bytes = StaticSite(content);
        var command = new PushAppVersionCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, Version = version, FileName = "whatever.zip", Content = stream ?? new MemoryStream(bytes), DeclaredSizeBytes = bytes.Length };

        return (await SendAsAsync<PushAppVersionCommand, PushAppVersionResponse>(world.Editor, command)).Data;
    }

    private async Task<DeleteBuiltInPackageVersionResponseData> TakeBackAsync(AppWorld world, string version)
    {
        return (await SendAsAsync<DeleteAppVersionCommand, DeleteAppVersionResponse>(world.Editor, new DeleteAppVersionCommand { SpaceId = world.SpaceId, ProjectId = world.ProjectId, Version = version })).Data;
    }

    private async Task ShouldBeRefusedAsync(AppWorld world, string code, string sentence)
    {
        var stream = new WatchedStream(StaticSite("new"));

        var refused = await Should.ThrowAsync<AppUploadRefusedException>(() => UploadAsync(world, "2.0.0", stream: stream));

        refused.Message.ShouldBe(sentence);
        refused.Code.ShouldBe(code);
        stream.WasRead.ShouldBeFalse("it is refused before a byte is read");
        await ShouldSayAsync(world, canUpload: false, code);
    }

    private async Task ShouldSayAsync(AppWorld world, bool canUpload, string refusal)
    {
        AppDetailDto app = null;

        await Run<IMediator>(async mediator => app = (await mediator.RequestAsync<GetAppRequest, GetAppResponse>(new GetAppRequest { SpaceId = world.SpaceId, ProjectId = world.ProjectId })).Data, builder => builder.RegisterInstance<ICurrentUser>(new Publisher(world.Editor)).SingleInstance());

        (app.CanUpload, app.UploadRefusal).ShouldBe((canUpload, refusal));
    }

    private Task<BuiltInPackage> RowAsync(AppWorld world, string version) => QueryAsync(r => r.QueryNoTracking<BuiltInPackage>(p => p.FeedId == world.FeedId && p.Version == version).SingleOrDefaultAsync());

    private int StoredFiles() => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count();

    private Task<string> ConnectionStringAsync() => QueryAsync(r => Task.FromResult(r.Database.GetConnectionString()));

    private async Task ChangeOwnPropertyAsync(AppWorld world, string name, string value)
    {
        var processId = (await ProjectAsync(world.ProjectId)).DeploymentProcessId;
        var actions = await QueryAsync(r => (from step in r.QueryNoTracking<DeploymentStep>(s => s.ProcessId == processId) join action in r.QueryNoTracking<DeploymentAction>() on step.Id equals action.StepId select action.Id).ToListAsync());

        await Run<IRepository>(async repository => (await repository.ExecuteUpdateAsync<DeploymentActionProperty>(p => actions.Contains(p.ActionId) && p.PropertyName == name, s => s.SetProperty(p => p.PropertyValue, value), CancellationToken.None)).ShouldBeGreaterThan(0));
    }

    private Task AddOtherProjectAsync(AppWorld world, Elsewhere other, int? spaceId = null)
    {
        return Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var name = $"other-{Guid.NewGuid():N}"[..20];
            var project = new Project { Name = name, Slug = name, SpaceId = spaceId ?? world.SpaceId, Json = other.Json, IncludedLibraryVariableSetIds = "[]" };

            await AddAsync(project);
            var process = await AddAsync(new DeploymentProcess { ProjectId = project.Id, SpaceId = project.SpaceId, ProcessKind = other.Kind == "runbook" ? DeploymentProcessKind.Runbook : DeploymentProcessKind.ProjectDeployment, OwnerId = other.Kind == "runbook" ? 999 : null });

            if (other.Kind != "runbook") project.DeploymentProcessId = process.Id;
            if (other.Kind == "private") await repository.Database.ExecuteSqlAsync($"INSERT INTO project_access (project_id, space_id, access) VALUES ({project.Id}, {project.SpaceId}, {(int)ProjectAccess.Private})");

            await AddVariableAsync(project);
            await repository.UpdateAsync(project);
            await unitOfWork.SaveChangesAsync();
            await InsertStepAsync(repository, unitOfWork, process.Id, other, world.FeedId, owned: false);

            async Task<T> AddAsync<T>(T row) where T : class, IEntity
            {
                await repository.InsertAsync(row);
                await unitOfWork.SaveChangesAsync();

                return row;
            }

            async Task AddVariableAsync(Project owner)
            {
                var inLibrary = other.Kind == "variable, library set";
                var set = await AddAsync(new VariableSet { SpaceId = owner.SpaceId, Name = name, OwnerType = inLibrary ? VariableSetOwnerType.LibraryVariableSet : VariableSetOwnerType.Project, OwnerId = owner.Id });

                if (inLibrary) owner.IncludedLibraryVariableSetIds = $"[{(await AddAsync(new LibraryVariableSet { Name = name, SpaceId = owner.SpaceId, VariableSetId = set.Id, ContentType = "Variables", Json = "{}" })).Id}]";
                else owner.VariableSetId = set.Id;

                if (other.Value == null && other.Kind != "prompted") return;

                await AddAsync(new VariableEntity { VariableSetId = set.Id, Name = "Package", Value = "Acme" });
                var variable = await AddAsync(new VariableEntity { VariableSetId = set.Id, Name = "Package", Value = other.Value, IsSensitive = other.Kind == "sensitive", PromptLabel = other.Kind == "prompted" ? "Which?" : null });

                if (other.Kind == "variable, one environment") await AddAsync(new VariableScope { VariableId = variable.Id, ScopeType = VariableScopeType.Environment, ScopeValue = world.Scope.OtherEnvironmentId.ToString() });
            }
        });
    }

    private Task AddStepAsync(int processId, Elsewhere other, int feedId, bool owned = false) => Run<IRepository, IUnitOfWork>((repository, unitOfWork) => InsertStepAsync(repository, unitOfWork, processId, other, feedId, owned));

    private static async Task InsertStepAsync(IRepository repository, IUnitOfWork unitOfWork, int processId, Elsewhere other, int feedId, bool owned)
    {
        var step = new DeploymentStep { ProcessId = processId, StepOrder = 50, Name = "Another step", StepType = "Action", Condition = "Success" };
        await repository.InsertAsync(step);
        await unitOfWork.SaveChangesAsync();

        if (owned) await repository.InsertAsync(new DeploymentStepProperty { StepId = step.Id, PropertyName = PublishedProjectMarker.OwnedStepProperty, PropertyValue = "true" });

        var action = new DeploymentAction { StepId = step.Id, ActionOrder = 1, Name = "Another step", ActionType = "Squid.Script", IsDisabled = other.Kind == "disabled" };
        await repository.InsertAsync(action);
        await unitOfWork.SaveChangesAsync();

        if (other.Kind == "channel") await repository.InsertAsync(new ActionChannel { ActionId = action.Id, ChannelId = 999 });

        var properties = new Dictionary<string, string>
        {
            [SpecialVariables.Action.PackageFeedId] = other.PackageId == null ? null : other.Feed ?? feedId.ToString(),
            [SpecialVariables.Action.PackageId] = other.PackageId,
            [KubernetesProperties.Containers] = other.Containers?.Replace("{feed}", feedId.ToString())
        };

        foreach (var (name, value) in properties.Where(p => p.Value != null)) await repository.InsertAsync(new DeploymentActionProperty { ActionId = action.Id, PropertyName = name, PropertyValue = value });

        await unitOfWork.SaveChangesAsync();
    }
}
