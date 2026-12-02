using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Environments;
using DeploymentEnvironment = Squid.Core.Persistence.Entities.Deployments.Environment;

namespace Squid.UnitTests.Services.Deployments.Environments;

/// <summary>
/// Environment names an agent registers with: when the registration names no space (0, the default of an agent that sends none) every
/// environment of those names matches, exactly as before spaces narrowed the lookup; a named space matches only its own.
/// </summary>
public class EnvironmentNameLookupSpaceTests
{
    private static readonly DeploymentEnvironment[] Environments =
    [
        new() { Id = 1, Name = "Production", SpaceId = 1 },
        new() { Id = 2, Name = "Production", SpaceId = 2 },
        new() { Id = 3, Name = "Staging", SpaceId = 2 },
        new() { Id = 4, Name = "Other", SpaceId = 1 }
    ];

    [Theory]
    [InlineData(0, new[] { 1, 2, 3 })]
    [InlineData(-1, new[] { 1, 2, 3 })]
    [InlineData(1, new[] { 1 })]
    [InlineData(2, new[] { 2, 3 })]
    [InlineData(3, new int[0])]
    public async Task NamesMatchEverySpace_UnlessASpaceIsNamed(int spaceId, int[] expected)
    {
        var repository = new Mock<IRepository>();
        repository.Setup(r => r.Query(It.IsAny<Expression<Func<DeploymentEnvironment, bool>>>())).Returns((Expression<Func<DeploymentEnvironment, bool>> predicate) => Environments.AsQueryable().Where(predicate).BuildMock());
        var provider = new EnvironmentDataProvider(Mock.Of<IUnitOfWork>(), repository.Object, Mock.Of<IResourceScopeFilter>());

        var found = await provider.GetEnvironmentsByNamesAsync(["Production", "Staging"], spaceId, CancellationToken.None);

        found.Select(e => e.Id).ShouldBe(expected, ignoreOrder: true);
    }
}
