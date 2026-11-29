using System.Linq;
using System.Reflection;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Models.Authorization;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// Pins which dimensions every list-filtered entity is narrowed by. A row whose column holds no id (a server task that is not a deployment,
/// an event about no project, a library variable set, a machine in no environment) is bound to nothing and stays visible to every caller
/// who holds the list's permission: that is deliberate, since no scope names it.
/// </summary>
public class ResourceScopeColumnMapTests
{
    [Theory]
    [InlineData(typeof(Project), "P")]
    [InlineData(typeof(ProjectGroup), "G")]
    [InlineData(typeof(DeploymentEnvironment), "E")]
    [InlineData(typeof(Release), "P")]
    [InlineData(typeof(Channel), "P")]
    [InlineData(typeof(DeploymentProcess), "P")]
    [InlineData(typeof(Deployment), "PE")]
    [InlineData(typeof(ServerTask), "PE")]
    [InlineData(typeof(Event), "PE")]
    [InlineData(typeof(VariableSet), "PE")]
    [InlineData(typeof(ResourceScopeTarget), "PGE")]
    public void Entity_IsNarrowedByExactlyThesePinnedDimensions(Type entity, string dimensions)
    {
        Dimensions(entity).ShouldBe(dimensions);
    }

    [Fact]
    public void EveryRegisteredEntity_IsPinned()
    {
        ResourceScopeColumnMap.ColumnTypes.Select(t => t.Name).OrderBy(n => n).ShouldBe(new[] { "Channel", "Deployment", "DeploymentProcess", "Environment", "Event", "Project", "ProjectGroup", "Release", "ResourceScopeTarget", "ServerTask", "VariableSet" }.OrderBy(n => n));
        ResourceScopeColumnMap.PlacementTypes.ShouldBe([typeof(Machine)], customMessage: "machines are narrowed in memory: every environment they belong to must be in scope");
    }

    private static string Dimensions(Type entity)
    {
        var columns = typeof(ResourceScopeColumnMap).GetMethod(nameof(ResourceScopeColumnMap.ColumnsOf))!.MakeGenericMethod(entity).Invoke(null, null)!;
        var present = new[] { ("P", "Project"), ("G", "ProjectGroup"), ("E", "Environment") }.Where(d => columns.GetType().GetProperty(d.Item2)!.GetValue(columns) != null);

        return string.Concat(present.Select(d => d.Item1));
    }
}
