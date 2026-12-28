using System.IO;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Events;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Retention;
using Squid.Core.Services.Packages.Storage;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Retention;

/// <summary>Deleting a stored version: refused while a release selects it, and its file is removed only when no other version points at the same blob.</summary>
public class BuiltInPackageDeletionServiceTests
{
    private const int FeedId = 5;

    private readonly Mock<IBuiltInFeedLocator> _feeds = new();
    private readonly Mock<IBuiltInPackageDataProvider> _packages = new();
    private readonly Mock<IBuiltInPackageRemover> _remover = new();
    private readonly Mock<IPackageBlobStoreRegistry> _registry = new();
    private readonly Mock<IPackageBlobStore> _store = new();
    private readonly Mock<IEventService> _events = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IBuiltInBlobLock> _lock = new();
    private bool _insideLock;

    public BuiltInPackageDeletionServiceTests()
    {
        _feeds.Setup(f => f.GetAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new ExternalFeed { Id = FeedId, SpaceId = 7 });
        _registry.Setup(r => r.ResolveAsync(3, It.IsAny<CancellationToken>())).ReturnsAsync(_store.Object);
        _lock.Setup(l => l.RunAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>())).Returns(async (int _, string _, Func<Task> work, CancellationToken _) =>
        {
            _insideLock = true;

            try { await work(); }
            finally { _insideLock = false; }
        });
    }

    private BuiltInPackageDeletionService Service() => new(_feeds.Object, _packages.Object, _remover.Object, new BuiltInBlobRemover(_remover.Object, _registry.Object, _lock.Object), _events.Object, _unitOfWork.Object);

    private static DeleteBuiltInPackageVersionCommand Command() => new() { SpaceId = 7, PackageId = "Acme.Web", Version = "1.0.0" };

    private void StoredVersion() => _packages.Setup(p => p.GetAsync(FeedId, "Acme.Web", "1.0.0", It.IsAny<CancellationToken>())).ReturnsAsync(Row());

    private static BuiltInPackage Row() => new() { Id = 11, SpaceId = 7, FeedId = FeedId, PackageId = "Acme.Web", Version = "1.0.0", StoreId = 3, BlobKey = "blobs/a.zip" };

    private void RemoverDeletes() => _remover.Setup(r => r.DeleteIfUnusedAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(true);

    [Fact]
    public async Task Delete_OfAVersionThatDoesNotExist_IsNotFound_AndTouchesNothing()
    {
        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => Service().DeleteVersionAsync(Command(), CancellationToken.None));

        _remover.Verify(r => r.DeleteIfUnusedAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _store.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_WhenAReleaseSelectsTheVersion_IsRefused_AndTheBlobIsKept()
    {
        StoredVersion();
        _remover.Setup(r => r.DeleteIfUnusedAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Should.ThrowAsync<PackageVersionInUseException>(() => Service().DeleteVersionAsync(Command(), CancellationToken.None));

        _store.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _events.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_WhenTheRowWasRemovedByAnotherCallInBetween_IsNotFoundRatherThanInUse()
    {
        _packages.SetupSequence(p => p.GetAsync(FeedId, "Acme.Web", "1.0.0", It.IsAny<CancellationToken>()))
            .ReturnsAsync(Row())
            .ReturnsAsync((BuiltInPackage)null);
        _remover.Setup(r => r.DeleteIfUnusedAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Should.ThrowAsync<BuiltInPackageNotFoundException>(() => Service().DeleteVersionAsync(Command(), CancellationToken.None));
    }

    [Fact]
    public async Task Delete_DeletesTheBlob_WhenNoOtherVersionUsesIt()
    {
        StoredVersion();
        RemoverDeletes();
        _remover.Setup(r => r.IsBlobReferencedAsync(3, "blobs/a.zip", It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Service().DeleteVersionAsync(Command(), CancellationToken.None);

        _store.Verify(s => s.DeleteAsync("blobs/a.zip", It.IsAny<CancellationToken>()), Times.Once);
    }

    // A push that reuses the file takes the same lock around its check and its row insert, so the check for other references and the removal must be one locked step.
    [Fact]
    public async Task Delete_ChecksForOtherReferences_AndRemovesTheFile_BothUnderTheFilesLock()
    {
        StoredVersion();
        RemoverDeletes();

        var checkedInside = false;
        var deletedInside = false;

        _remover.Setup(r => r.IsBlobReferencedAsync(3, "blobs/a.zip", It.IsAny<CancellationToken>())).Callback(() => checkedInside = _insideLock).ReturnsAsync(false);
        _store.Setup(s => s.DeleteAsync("blobs/a.zip", It.IsAny<CancellationToken>())).Callback(() => deletedInside = _insideLock).Returns(Task.CompletedTask);

        await Service().DeleteVersionAsync(Command(), CancellationToken.None);

        checkedInside.ShouldBeTrue();
        deletedInside.ShouldBeTrue();
        _lock.Verify(l => l.RunAsync(3, "blobs/a.zip", It.IsAny<Func<Task>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Delete_KeepsTheBlob_WhenAnotherVersionOrPackageStillPointsAtIt()
    {
        StoredVersion();
        RemoverDeletes();
        _remover.Setup(r => r.IsBlobReferencedAsync(3, "blobs/a.zip", It.IsAny<CancellationToken>())).ReturnsAsync(true);

        await Service().DeleteVersionAsync(Command(), CancellationToken.None);

        _store.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Delete_StillSucceeds_WhenTheStoreCannotRemoveTheBlob()
    {
        StoredVersion();
        RemoverDeletes();
        _remover.Setup(r => r.IsBlobReferencedAsync(3, "blobs/a.zip", It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _store.Setup(s => s.DeleteAsync("blobs/a.zip", It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("disk gone"));

        await Should.NotThrowAsync(() => Service().DeleteVersionAsync(Command(), CancellationToken.None));
    }

    [Fact]
    public async Task Delete_RecordsADocumentDeletedEvent_ForTheSpace()
    {
        StoredVersion();
        RemoverDeletes();

        RecordEventRequest recorded = null;
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).Callback<RecordEventRequest, CancellationToken>((request, _) => recorded = request).Returns(Task.CompletedTask);

        await Service().DeleteVersionAsync(Command(), CancellationToken.None);

        recorded.Category.ShouldBe(EventCategory.DocumentDeleted);
        recorded.SpaceId.ShouldBe(7);

        var references = recorded.References.ShouldBeOfType<DocumentEventReferences>();

        references.DocumentType.ShouldBe("BuiltInPackage");
        references.Name.ShouldBe("Acme.Web 1.0.0");
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.AtLeastOnce);
    }

    [Fact]
    public async Task Delete_StillSucceeds_WhenTheAuditEventCannotBeWritten()
    {
        StoredVersion();
        RemoverDeletes();
        _events.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("audit down"));

        await Should.NotThrowAsync(() => Service().DeleteVersionAsync(Command(), CancellationToken.None));
    }

    [Fact]
    public async Task TryDelete_ReturnsFalse_WhenTheVersionIsInUse_AndTrueWhenDeleted_AndFalseWhenItIsGone()
    {
        _remover.Setup(r => r.FindAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(Row());
        _remover.Setup(r => r.FindAsync(12, It.IsAny<CancellationToken>())).ReturnsAsync(new BuiltInPackage { Id = 12, SpaceId = 7, PackageId = "Acme.Web", Version = "2.0.0", StoreId = 3, BlobKey = "blobs/b.zip" });
        _remover.Setup(r => r.DeleteIfFreeAsync(12, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _remover.Setup(r => r.DeleteIfFreeAsync(11, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await Service().TryDeleteAsync(12, CancellationToken.None)).ShouldBeFalse();
        (await Service().TryDeleteAsync(11, CancellationToken.None)).ShouldBeTrue();
        (await Service().TryDeleteAsync(99, CancellationToken.None)).ShouldBeFalse();
    }
}
