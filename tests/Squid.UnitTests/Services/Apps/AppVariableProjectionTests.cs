using System.Collections.Generic;
using System.Linq;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Apps;

public class AppVariableProjectionTests
{
    private const int Here = 7;

    private static StoredAppVariable Row(int id, string value, bool secret = false, string name = "A", string part = null, params (VariableScopeType, string)[] scopes) =>
        new(id, name, secret, value, 0, scopes.Length == 0 ? [(VariableScopeType.Environment, "7")] : scopes) { Part = part };

    private static bool? InUse(StoredAppVariable stored, params StoredAppVariable[] online) => AppVariableProjection.Describe([stored], online, Here).ShouldHaveSingleItem().InUse;

    [Theory]
    [InlineData(1, "x", false, true)]       // the same row
    [InlineData(2, "x", false, true)]       // written anew by a save of the page, with the same value
    [InlineData(2, "y", false, false)]
    [InlineData(1, "x", true, true)]
    [InlineData(2, "x", true, null)]        // saying "the same" would confirm a guess, and so would "another"
    [InlineData(2, "y", true, null)]
    public void OneIsInUse_WhenTheOnlineVersionHasItAsItIsNow(int onlineId, string onlineValue, bool secret, bool? expected)
    {
        InUse(Row(1, "x", secret), Row(onlineId, onlineValue, secret)).ShouldBe(expected);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void ASecretThatBecameNone_OrTheOtherWay_IsNotCompared(bool isSecretNow, bool wasSecret)
    {
        InUse(Row(1, "x", isSecretNow), Row(2, "x", wasSecret)).ShouldBeNull();
    }

    [Fact]
    public void NothingLikeIt_OnlineIsNotInUse()
    {
        InUse(Row(1, "x")).ShouldBe(false);
        InUse(Row(1, "x", secret: true)).ShouldBe(false);
        InUse(Row(1, "x"), Row(2, "x", name: "B")).ShouldBe(false);
        InUse(Row(1, "x"), Row(2, "x", part: "api")).ShouldBe(false, "the same name for a part is another variable");
        InUse(Row(1, "x"), Row(2, "x", name: "a")).ShouldBe(false, "the app reads the name as it is written");
        InUse(Row(1, "x"), Row(2, "x", scopes: (VariableScopeType.Environment, "8"))).ShouldBe(false, "it had it in another environment");
        InUse(Row(1, "x"), Row(2, "x", scopes: (VariableScopeType.Role, "web"))).ShouldBe(false, "that one is from the Variables page");
        InUse(Row(1, "x", scopes: (VariableScopeType.Role, "web")), Row(1, "x", scopes: (VariableScopeType.Environment, "8"))).ShouldBe(false);
    }

    [Fact]
    public void WhatTheOnlineVersionHas_IsNotKnown_SoNothingIsSaid()
    {
        AppVariableProjection.Describe([Row(1, "x")], null, Here).ShouldHaveSingleItem().InUse.ShouldBeNull();
    }

    [Fact]
    public void ASecretHasNoValue_AndOnlyWhatAppliesHereIsListed()
    {
        var items = AppVariableProjection.Describe(
        [
            Row(1, "for the part", part: "api"), Row(2, "z", name: "b"), Row(3, "cipher", secret: true, name: "C"), Row(4, "elsewhere", name: "D", scopes: (VariableScopeType.Environment, "8")),
            Row(5, "all", name: "E", scopes: (VariableScopeType.Role, "web")), Row(6, "two", name: "F", scopes: [(VariableScopeType.Environment, "7"), (VariableScopeType.Environment, "8")])
        ], [], Here);

        items.Select(i => (i.Name, i.Part, i.Value, i.IsSensitive, i.IsFromVariablesPage)).ShouldBe(
        [
            ("b", null, "z", false, false), ("C", null, null, true, false), ("E", null, "all", false, true), ("F", null, "two", false, true), ("A", "api", "for the part", false, false)
        ]);
    }

    [Fact]
    public void ASnapshot_IsReadLikeWhatIsStored_AndOnlyTheProjectsOwnSet()
    {
        var scopes = new List<VariableScopeDto> { new() { ScopeType = VariableScopeType.Environment, ScopeValue = "7" } };
        VariableDto[] snapshot =
        [
            new() { Id = 1, VariableSetId = 5, Name = AppVariableNames.Name("A"), Value = "x", Scopes = scopes }, new() { Id = 2, VariableSetId = 5, Name = AppVariableNames.Name("B", "api"), IsSensitive = true, Scopes = scopes },
            new() { Id = 3, VariableSetId = 5, Name = "Ordinary" }, new() { Id = 4, VariableSetId = 6, Name = AppVariableNames.Name("OF_A_LIBRARY") }
        ];

        var read = AppVariableProjection.Read(snapshot, 5);

        read.Select(v => (v.Id, v.Name, v.Part, v.IsSensitive, v.IsOwnedIn(Here))).ShouldBe([(1, "A", null, false, true), (2, "B", "api", true, true)]);
    }
}
