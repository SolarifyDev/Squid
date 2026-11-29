using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization.Scopes;

public class ResourceScopeTargetsTests
{
    [Fact]
    public void ReleaseAndEnvironment_CombineIntoOnePlacement()
    {
        var combined = ResourceScopeTargets.Combine([[new ResourceScopeTarget(1, 10)], [new ResourceScopeTarget(EnvironmentId: 100)]]);

        combined.ShouldBe([new ResourceScopeTarget(1, 10, 100)]);
    }

    [Fact]
    public void TargetsOfOneProperty_StaySeparate()
    {
        var combined = ResourceScopeTargets.Combine([[new ResourceScopeTarget(1, 10), new ResourceScopeTarget(2, 20)]]);

        combined.ShouldBe([new ResourceScopeTarget(1, 10), new ResourceScopeTarget(2, 20)]);
    }

    [Fact]
    public void AgreeingProperties_Unify()
    {
        var combined = ResourceScopeTargets.Combine([[new ResourceScopeTarget(1, 10)], [new ResourceScopeTarget(1, 10)], [new ResourceScopeTarget(ProjectGroupId: 10)]]);

        combined.ShouldBe([new ResourceScopeTarget(1, 10)]);
    }

    [Fact]
    public void DisagreeingProjects_KeepBothPlacements()
    {
        var combined = ResourceScopeTargets.Combine([[new ResourceScopeTarget(1, 10)], [new ResourceScopeTarget(2, 20)], [new ResourceScopeTarget(EnvironmentId: 100)]]);

        combined.ShouldBe([new ResourceScopeTarget(1, 10, 100), new ResourceScopeTarget(2, 20, 100)], ignoreOrder: true);
    }

    [Fact]
    public void MovingAProjectToAnotherGroup_ChecksTheNewGroupOnItsOwn()
    {
        var combined = ResourceScopeTargets.Combine([[new ResourceScopeTarget(1, 10)], [new ResourceScopeTarget(ProjectGroupId: 20)]]);

        combined.ShouldBe([new ResourceScopeTarget(1, 10), new ResourceScopeTarget(ProjectGroupId: 20)], ignoreOrder: true);
    }

    [Fact]
    public void DisagreeingEnvironments_KeepBoth()
    {
        var combined = ResourceScopeTargets.Combine([[new ResourceScopeTarget(EnvironmentId: 100), new ResourceScopeTarget(EnvironmentId: 200)], [new ResourceScopeTarget(EnvironmentId: 300)]]);

        combined.ShouldBe([new ResourceScopeTarget(EnvironmentId: 100), new ResourceScopeTarget(EnvironmentId: 300), new ResourceScopeTarget(EnvironmentId: 200)], ignoreOrder: true);
    }

    [Fact]
    public void NothingResolved_HasNoTargets()
    {
        ResourceScopeTargets.Combine([[], []]).ShouldBeEmpty();
        ResourceScopeTargets.Combine([]).ShouldBeEmpty();
    }

    [Fact]
    public void UnresolvedProperty_DoesNotDropTheOthers()
    {
        var combined = ResourceScopeTargets.Combine([[], [new ResourceScopeTarget(EnvironmentId: 100)]]);

        combined.ShouldBe([new ResourceScopeTarget(EnvironmentId: 100)]);
    }
}
