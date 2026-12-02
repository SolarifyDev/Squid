using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Channel;

namespace Squid.UnitTests.Services.Deployments.Channels;

/// <summary>Every write of a channel's project and lifecycle goes through the same-space check before anything is written: a new channel (create, or the legacy update that adds one) in the model's space, a stored channel in the space it is stored in, which an update never changes.</summary>
public class ChannelServiceSpaceReferenceTests
{
    private const int StoredSpace = 3;

    private readonly Mock<IChannelDataProvider> _channels = new();
    private readonly Mock<ISpaceReferenceValidator> _spaceReferences = new();
    private readonly ChannelService _sut;

    public ChannelServiceSpaceReferenceTests()
    {
        var mapper = new MapperConfiguration(cfg => cfg.AddProfile<ChannelMapping>()).CreateMapper();

        _sut = new ChannelService(mapper, _channels.Object, _spaceReferences.Object);

        _channels.Setup(p => p.GetChannelByIdAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(() => new Channel { Id = 1, SpaceId = StoredSpace, Name = "stored", ProjectId = 20, LifecycleId = 30 });
    }

    public enum Write { Create, LegacyUpdate, Update }

    private static CreateOrUpdateChannelModel Model(int spaceId, int projectId = 21, int? lifecycleId = 31) => new() { Name = "c", ProjectId = projectId, LifecycleId = lifecycleId, SpaceId = spaceId };

    private Task Send(Write write, CreateOrUpdateChannelModel model) => write switch
    {
        Write.Create => _sut.CreateChannelAsync(new CreateChannelCommand { Channel = model }, CancellationToken.None),
        Write.LegacyUpdate => _sut.UpdateChannelAsync(new UpdateChannelCommand { Channel = model }, CancellationToken.None),
        _ => _sut.UpdateChannelAsync(new UpdateChannelCommand { Id = 1, Channel = model }, CancellationToken.None)
    };

    private void VerifyChecked(int spaceId, ResourceKind kind, int[] ids, int[] stored) => _spaceReferences.Verify(v => v.EnsureInSpaceAsync(spaceId, kind, It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(ids)), It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(stored)), It.IsAny<CancellationToken>()), Times.Once);

    [Theory]
    [InlineData(Write.Create)]
    [InlineData(Write.LegacyUpdate)]
    public async Task NewChannel_ChecksItsProjectAndLifecycle_InTheModelSpace_WithNothingStored(Write write)
    {
        await Send(write, Model(4));

        VerifyChecked(4, ResourceKind.Project, [21], []);
        VerifyChecked(4, ResourceKind.Lifecycle, [31], []);
    }

    [Fact]
    public async Task Update_ChecksInTheStoredSpace_KeepingWhatTheChannelAlreadyReferences_AndStaysInThatSpace()
    {
        Channel saved = null;
        _channels.Setup(p => p.UpdateChannelAsync(It.IsAny<Channel>(), It.IsAny<bool>(), It.IsAny<CancellationToken>())).Callback<Channel, bool, CancellationToken>((channel, _, _) => saved = channel);

        await Send(Write.Update, Model(99));

        VerifyChecked(StoredSpace, ResourceKind.Project, [21], [20]);
        VerifyChecked(StoredSpace, ResourceKind.Lifecycle, [31], [30]);
        saved.SpaceId.ShouldBe(StoredSpace);
    }

    [Fact]
    public async Task NoLifecycle_InheritsTheProjects_AndIsNoReference()
    {
        await Send(Write.Update, Model(StoredSpace, lifecycleId: null));

        VerifyChecked(StoredSpace, ResourceKind.Lifecycle, [], [30]);
    }

    [Theory]
    [InlineData(Write.Create)]
    [InlineData(Write.LegacyUpdate)]
    [InlineData(Write.Update)]
    public async Task WithoutAModel_NothingIsChecked(Write write)
    {
        await Send(write, null);

        _spaceReferences.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(Write.Create)]
    [InlineData(Write.LegacyUpdate)]
    [InlineData(Write.Update)]
    public async Task RefusedReferences_WriteNothing(Write write)
    {
        _spaceReferences.Setup(v => v.EnsureInSpaceAsync(It.IsAny<int>(), It.IsAny<ResourceKind>(), It.IsAny<IEnumerable<int>>(), It.IsAny<IEnumerable<int>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReferencesOutsideSpaceException(StoredSpace, ResourceKind.Project, [99]));

        await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => Send(write, Model(4)));

        _channels.Verify(p => p.AddChannelAsync(It.IsAny<Channel>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _channels.Verify(p => p.UpdateChannelAsync(It.IsAny<Channel>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
