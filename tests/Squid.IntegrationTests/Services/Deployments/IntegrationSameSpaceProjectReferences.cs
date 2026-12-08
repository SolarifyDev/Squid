using System.Threading;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.Project;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Models.Deployments.Channel;
using Squid.Message.Models.Deployments.Project;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.IntegrationTests.Services.Deployments;

/// <summary>
/// Real Postgres, real DI: a project of space 1 may only reference the project group, lifecycle and library variable sets of space 1, and a
/// channel of space 1 only the project and lifecycle of space 1. A reference to another space or to nothing is refused naming only the kind
/// and the bad ids, and nothing is written; a record already stored with a bad reference keeps saving while the write adds none.
/// </summary>
public class IntegrationSameSpaceProjectReferences : IntegrationTestBase<IntegrationSameSpaceProjectReferences>
{
    private const int SpaceId = 1;
    private const int OtherSpaceId = 2;
    private const int Missing = 987654;

    private sealed record SpaceRows(int Group, int Lifecycle, int LibrarySet);

    public IntegrationSameSpaceProjectReferences() : base("SameSpaceProjectReferences", "squid_it_same_space_project_references")
    {
    }

    // ── Project ──────────────────────────────────────────────────────────────

    public enum ProjectReference { Group, Lifecycle, LibrarySet, MissingLifecycle }

    [Theory]
    [InlineData(ProjectReference.Group, "ProjectGroup")]
    [InlineData(ProjectReference.Lifecycle, "Lifecycle")]
    [InlineData(ProjectReference.LibrarySet, "LibraryVariableSet")]
    [InlineData(ProjectReference.MissingLifecycle, "Lifecycle")]
    public async Task Project_Create_ReferencingAnotherSpaceOrNothing_IsRefused_AndWritesNothing(ProjectReference reference, string kind)
    {
        var (own, foreign) = (await SeedSpaceAsync(SpaceId), await SeedSpaceAsync(OtherSpaceId));
        var model = ProjectModel(own);
        var bad = Point(model, reference, foreign);

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IProjectService>(s => s.CreateProjectAsync(new CreateProjectCommand { Project = model }, CancellationToken.None)));

        refused.Message.ShouldBe($"{kind} {bad} not found in space {SpaceId}");
        (await Run<IRepository, int>(r => r.QueryNoTracking<ProjectEntity>().CountAsync())).ShouldBe(0);
        (await Run<IRepository, int>(r => r.QueryNoTracking<Channel>().CountAsync())).ShouldBe(0);
    }

    [Theory]
    [InlineData(ProjectReference.Group, "ProjectGroup")]
    [InlineData(ProjectReference.Lifecycle, "Lifecycle")]
    [InlineData(ProjectReference.LibrarySet, "LibraryVariableSet")]
    [InlineData(ProjectReference.MissingLifecycle, "Lifecycle")]
    public async Task Project_Update_AddingAReferenceOutsideTheStoredSpace_IsRefused_AndKeepsTheStoredOnes(ProjectReference reference, string kind)
    {
        var (own, foreign) = (await SeedSpaceAsync(SpaceId), await SeedSpaceAsync(OtherSpaceId));
        var id = await CreateProjectAsync(ProjectModel(own));
        var model = ProjectModel(own);
        var bad = Point(model, reference, foreign);

        model.SpaceId = OtherSpaceId;

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IProjectService>(s => s.UpdateProjectAsync(new UpdateProjectCommand { Id = id, Project = model }, CancellationToken.None)));

        refused.Message.ShouldBe($"{kind} {bad} not found in space {SpaceId}");
        await ShouldStoreProjectAsync(id, own.Group, own.Lifecycle, $"[{own.LibrarySet}]");
    }

    [Fact]
    public async Task Project_StoredWithReferencesOfAnotherSpace_KeepsSaving_ButCannotAddAnother()
    {
        var (own, foreign) = (await SeedSpaceAsync(SpaceId), await SeedSpaceAsync(OtherSpaceId));
        var secondForeign = await SeedSpaceAsync(OtherSpaceId);
        var id = await CreateProjectAsync(ProjectModel(own));

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var project = await repository.Query<ProjectEntity>(p => p.Id == id).SingleAsync();
            (project.ProjectGroupId, project.LifecycleId, project.IncludedLibraryVariableSetIds) = (foreign.Group, foreign.Lifecycle, $"[{foreign.LibrarySet}]");
            await unitOfWork.SaveChangesAsync();
        });

        var kept = ProjectModel(foreign);
        var added = ProjectModel(foreign);
        added.IncludedLibraryVariableSetIds = [foreign.LibrarySet, secondForeign.LibrarySet];

        await Run<IProjectService>(s => s.UpdateProjectAsync(new UpdateProjectCommand { Id = id, Project = kept }, CancellationToken.None));
        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IProjectService>(s => s.UpdateProjectAsync(new UpdateProjectCommand { Id = id, Project = added }, CancellationToken.None)));

        refused.Message.ShouldBe($"LibraryVariableSet {secondForeign.LibrarySet} not found in space {SpaceId}");
        await ShouldStoreProjectAsync(id, foreign.Group, foreign.Lifecycle, $"[{foreign.LibrarySet}]");
    }

    [Fact]
    public async Task Project_CreateAndUpdate_WithReferencesOfTheOwnSpace_StillSucceed()
    {
        var own = await SeedSpaceAsync(SpaceId);
        var other = await SeedSpaceAsync(SpaceId);
        var id = await CreateProjectAsync(ProjectModel(own));

        await Run<IProjectService>(s => s.UpdateProjectAsync(new UpdateProjectCommand { Id = id, Project = ProjectModel(other) }, CancellationToken.None));

        await ShouldStoreProjectAsync(id, other.Group, other.Lifecycle, $"[{other.LibrarySet}]");
    }

    // ── Channel ──────────────────────────────────────────────────────────────

    public enum ChannelReference { Project, Lifecycle, MissingLifecycle }

    [Theory]
    [InlineData(ChannelReference.Project, "Project")]
    [InlineData(ChannelReference.Lifecycle, "Lifecycle")]
    [InlineData(ChannelReference.MissingLifecycle, "Lifecycle")]
    public async Task Channel_CreateAndUpdate_ReferencingAnotherSpaceOrNothing_AreRefused_AndWriteNothing(ChannelReference reference, string kind)
    {
        var (own, foreign) = (await SeedSpaceAsync(SpaceId), await SeedSpaceAsync(OtherSpaceId));
        var (ownProject, foreignProject) = (await CreateProjectAsync(ProjectModel(own)), await CreateProjectAsync(ProjectModel(foreign, OtherSpaceId)));
        var channelId = await CreateChannelAsync(ChannelModel(ownProject, own.Lifecycle));
        var model = ChannelModel(ownProject, own.Lifecycle);
        var bad = Point(model, reference, foreignProject, foreign.Lifecycle);

        var refusedCreate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IChannelService>(s => s.CreateChannelAsync(new CreateChannelCommand { Channel = model }, CancellationToken.None)));
        var refusedLegacyUpdate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IChannelService>(s => s.UpdateChannelAsync(new UpdateChannelCommand { Channel = model }, CancellationToken.None)));
        var refusedUpdate = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IChannelService>(s => s.UpdateChannelAsync(new UpdateChannelCommand { Id = channelId, Channel = model }, CancellationToken.None)));

        foreach (var refused in new[] { refusedCreate, refusedLegacyUpdate, refusedUpdate }) refused.Message.ShouldBe($"{kind} {bad} not found in space {SpaceId}");
        (await Run<IRepository, int>(r => r.QueryNoTracking<Channel>(c => c.Name == model.Name).CountAsync())).ShouldBe(0);
        await ShouldStoreChannelAsync(channelId, ownProject, own.Lifecycle, SpaceId);
    }

    [Fact]
    public async Task Channel_Update_StaysInItsStoredSpace_WhateverSpaceTheBodyNames()
    {
        var own = await SeedSpaceAsync(SpaceId);
        var ownProject = await CreateProjectAsync(ProjectModel(own));
        var channelId = await CreateChannelAsync(ChannelModel(ownProject, own.Lifecycle));
        var moved = ChannelModel(ownProject, own.Lifecycle);

        moved.SpaceId = OtherSpaceId;

        await Run<IChannelService>(s => s.UpdateChannelAsync(new UpdateChannelCommand { Id = channelId, Channel = moved }, CancellationToken.None));

        await ShouldStoreChannelAsync(channelId, ownProject, own.Lifecycle, SpaceId);
    }

    [Fact]
    public async Task Channel_StoredWithALifecycleOfAnotherSpace_KeepsSaving_ButCannotSwitchToAnother()
    {
        var (own, foreign) = (await SeedSpaceAsync(SpaceId), await SeedSpaceAsync(OtherSpaceId));
        var secondForeign = await SeedSpaceAsync(OtherSpaceId);
        var ownProject = await CreateProjectAsync(ProjectModel(own));
        var channelId = await CreateChannelAsync(ChannelModel(ownProject, own.Lifecycle));

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            (await repository.Query<Channel>(c => c.Id == channelId).SingleAsync()).LifecycleId = foreign.Lifecycle;
            await unitOfWork.SaveChangesAsync();
        });

        await Run<IChannelService>(s => s.UpdateChannelAsync(new UpdateChannelCommand { Id = channelId, Channel = ChannelModel(ownProject, foreign.Lifecycle) }, CancellationToken.None));
        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Run<IChannelService>(s => s.UpdateChannelAsync(new UpdateChannelCommand { Id = channelId, Channel = ChannelModel(ownProject, secondForeign.Lifecycle) }, CancellationToken.None)));

        refused.Message.ShouldBe($"Lifecycle {secondForeign.Lifecycle} not found in space {SpaceId}");
        await ShouldStoreChannelAsync(channelId, ownProject, foreign.Lifecycle, SpaceId);
    }

    [Fact]
    public async Task Channel_CreateAndUpdate_InTheOwnSpace_OrInheritingTheProjectLifecycle_StillSucceed()
    {
        var own = await SeedSpaceAsync(SpaceId);
        var ownProject = await CreateProjectAsync(ProjectModel(own));
        var channelId = await CreateChannelAsync(ChannelModel(ownProject, own.Lifecycle));

        await Run<IChannelService>(s => s.UpdateChannelAsync(new UpdateChannelCommand { Id = channelId, Channel = ChannelModel(ownProject, null) }, CancellationToken.None));

        await ShouldStoreChannelAsync(channelId, ownProject, null, SpaceId);
    }

    // ── Models ───────────────────────────────────────────────────────────────

    private static CreateOrUpdateProjectModel ProjectModel(SpaceRows rows, int spaceId = SpaceId) => new() { Name = $"p-{Guid.NewGuid():N}", Slug = $"p-{Guid.NewGuid():N}", ProjectGroupId = rows.Group, LifecycleId = rows.Lifecycle, IncludedLibraryVariableSetIds = [rows.LibrarySet], Json = "{}", SpaceId = spaceId };

    private static CreateOrUpdateChannelModel ChannelModel(int projectId, int? lifecycleId) => new() { Name = $"c-{Guid.NewGuid():N}", Slug = $"c-{Guid.NewGuid():N}", ProjectId = projectId, LifecycleId = lifecycleId, SpaceId = SpaceId };

    private static int Point(CreateOrUpdateProjectModel model, ProjectReference reference, SpaceRows foreign)
    {
        switch (reference)
        {
            case ProjectReference.Group: return model.ProjectGroupId = foreign.Group;
            case ProjectReference.Lifecycle: return model.LifecycleId = foreign.Lifecycle;
            case ProjectReference.LibrarySet: model.IncludedLibraryVariableSetIds.Add(foreign.LibrarySet); return foreign.LibrarySet;
            default: return model.LifecycleId = Missing;
        }
    }

    private static int Point(CreateOrUpdateChannelModel model, ChannelReference reference, int foreignProject, int foreignLifecycle) => reference switch
    {
        ChannelReference.Project => model.ProjectId = foreignProject,
        ChannelReference.Lifecycle => (model.LifecycleId = foreignLifecycle).Value,
        _ => (model.LifecycleId = Missing).Value
    };

    // ── Rows ─────────────────────────────────────────────────────────────────

    // Spaces are plain ids on the rows: the test database is emptied between tests, so no space row is relied on.
    private async Task<SpaceRows> SeedSpaceAsync(int spaceId)
    {
        var group = new ProjectGroup { Name = $"g-{Guid.NewGuid():N}", Slug = $"g-{Guid.NewGuid():N}", Description = string.Empty, SpaceId = spaceId };
        var lifecycle = new Lifecycle { Name = $"l-{Guid.NewGuid():N}", Slug = $"l-{Guid.NewGuid():N}", SpaceId = spaceId };
        var librarySet = new LibraryVariableSet { Name = $"lvs-{Guid.NewGuid():N}", ContentType = "Variables", Json = "{}", SpaceId = spaceId, Version = 1 };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(group);
            await repository.InsertAsync(lifecycle);
            await repository.InsertAsync(librarySet);
            await unitOfWork.SaveChangesAsync();
        });

        return new SpaceRows(group.Id, lifecycle.Id, librarySet.Id);
    }

    private Task<int> CreateProjectAsync(CreateOrUpdateProjectModel model) => Run<IProjectService, int>(async s => (await s.CreateProjectAsync(new CreateProjectCommand { Project = model }, CancellationToken.None)).Data.Id);

    private Task<int> CreateChannelAsync(CreateOrUpdateChannelModel model) => Run<IChannelService, int>(async s => (await s.CreateChannelAsync(new CreateChannelCommand { Channel = model }, CancellationToken.None)).Data.Id);

    private async Task ShouldStoreProjectAsync(int id, int group, int lifecycle, string librarySets)
    {
        var stored = await Run<IRepository, ProjectEntity>(r => r.QueryNoTracking<ProjectEntity>(p => p.Id == id).SingleAsync());

        (stored.ProjectGroupId, stored.LifecycleId, stored.IncludedLibraryVariableSetIds, stored.SpaceId).ShouldBe((group, lifecycle, librarySets, SpaceId));
    }

    private async Task ShouldStoreChannelAsync(int id, int project, int? lifecycle, int spaceId)
    {
        var stored = await Run<IRepository, Channel>(r => r.QueryNoTracking<Channel>(c => c.Id == id).SingleAsync());

        (stored.ProjectId, stored.LifecycleId, stored.SpaceId).ShouldBe((project, lifecycle, spaceId));
    }
}
