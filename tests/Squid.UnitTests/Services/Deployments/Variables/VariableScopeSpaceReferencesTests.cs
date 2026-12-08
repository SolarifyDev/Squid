using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Variables;

/// <summary>Which scope values are references by id, and that a save checks each id kind once against what the set already stores.</summary>
public class VariableScopeSpaceReferencesTests
{
    private const int Space = 3;
    private const int SetId = 40;

    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<ISpaceReferenceValidator> _validator = new();
    private readonly VariableScopeSpaceReferences _sut;

    public VariableScopeSpaceReferencesTests()
    {
        _sut = new VariableScopeSpaceReferences(_repository.Object, _validator.Object);

        Seed(new Variable { Id = 1, VariableSetId = SetId }, new Variable { Id = 2, VariableSetId = 99 });
        Seed(new VariableScope { VariableId = 1, ScopeType = VariableScopeType.Environment, ScopeValue = "8" }, new VariableScope { VariableId = 1, ScopeType = VariableScopeType.Role, ScopeValue = "9" }, new VariableScope { VariableId = 2, ScopeType = VariableScopeType.Environment, ScopeValue = "7" });
    }

    [Theory]
    [InlineData(VariableScopeType.Environment, "5", 5)]
    [InlineData(VariableScopeType.Machine, "5", 5)]
    [InlineData(VariableScopeType.Channel, "5", 5)]
    [InlineData(VariableScopeType.Action, "5", 5)]
    [InlineData(VariableScopeType.Process, "5", 5)]
    [InlineData(VariableScopeType.Role, "5", null)]
    [InlineData(VariableScopeType.Environment, "Production", null)]
    [InlineData(VariableScopeType.Environment, "05", null)]
    [InlineData(VariableScopeType.Environment, " 5", null)]
    [InlineData(VariableScopeType.Environment, "+5", null)]
    [InlineData(VariableScopeType.Environment, "-5", null)]
    [InlineData(VariableScopeType.Machine, "0", null)]
    [InlineData(VariableScopeType.Environment, "", null)]
    [InlineData(VariableScopeType.Environment, null, null)]
    [InlineData(VariableScopeType.Environment, "99999999999", null)]
    public void OnlyTheIdTextTheScopeMatcherComparesIsAReference(VariableScopeType type, string value, int? expectedId)
    {
        var scopes = VariableScopeSpaceReferences.IdScopes([(type, value)]);

        scopes.Select(s => (int?)s.Id).SingleOrDefault().ShouldBe(expectedId);
    }

    [Fact]
    public async Task EachIdKind_IsCheckedOnce_AgainstTheStoredIdsOfTheSet()
    {
        var variables = new[] { Variable((VariableScopeType.Environment, "5"), (VariableScopeType.Machine, "6"), (VariableScopeType.Role, "web")), Variable((VariableScopeType.Environment, "8"), (VariableScopeType.Action, "11"), (VariableScopeType.Process, "12"), (VariableScopeType.Channel, "13")) };

        await _sut.EnsureInSpaceAsync(Space, variables, SetId, CancellationToken.None);

        VerifyChecked(ResourceKind.Environment, [5, 8], [8]);
        VerifyChecked(ResourceKind.Machine, [6], []);
        VerifyChecked(ResourceKind.Channel, [13], []);
        VerifyChecked(ResourceKind.DeploymentAction, [11], []);
        VerifyChecked(ResourceKind.DeploymentProcess, [12], []);
        _validator.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ANewSet_HasNothingStored()
    {
        await _sut.EnsureInSpaceAsync(Space, [Variable((VariableScopeType.Environment, "8"))], 0, CancellationToken.None);

        VerifyChecked(ResourceKind.Environment, [8], []);
        _repository.Verify(r => r.QueryNoTracking(It.IsAny<Expression<Func<VariableScope, bool>>>()), Times.Never);
    }

    [Fact]
    public async Task ASaveWithNoIdScope_LooksNothingUp()
    {
        await _sut.EnsureInSpaceAsync(Space, [Variable((VariableScopeType.Role, "web"), (VariableScopeType.Environment, "Production")), new VariableModel { Scopes = null }], SetId, CancellationToken.None);
        await _sut.EnsureInSpaceAsync(Space, null, SetId, CancellationToken.None);

        _validator.VerifyNoOtherCalls();
        _repository.VerifyNoOtherCalls();
    }

    private static VariableModel Variable(params (VariableScopeType Type, string Value)[] scopes) => new() { Name = "v", Scopes = scopes.Select(s => new VariableScopeModel { ScopeType = s.Type, ScopeValue = s.Value }).ToList() };

    private void VerifyChecked(ResourceKind kind, int[] ids, int[] stored) => _validator.Verify(v => v.EnsureInSpaceAsync(Space, kind, It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(ids)), It.Is<IEnumerable<int>>(actual => actual.OrderBy(i => i).SequenceEqual(stored)), It.IsAny<CancellationToken>()), Times.Once);

    private void Seed<T>(params T[] rows) where T : class, IEntity
    {
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<T, bool>>>())).Returns((Expression<Func<T, bool>> predicate) => (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());
    }
}
