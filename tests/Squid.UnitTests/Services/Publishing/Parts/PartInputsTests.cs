using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing.Parts;

/// <summary>The one port and page an environment has, and the list that names them too.</summary>
public class PartInputsTests
{
    private static readonly List<AppPart> List = [new() { Name = "worker", Port = 9 }, new() { Name = "api", Public = true, Port = 8080, HealthPath = "/up" }];

    [Fact]
    public void ThePublicPart_SaysThem()
    {
        var inputs = new Dictionary<string, string>();

        PartInputs.AddTo(inputs, List);

        inputs.ShouldBe(new Dictionary<string, string> { [PlanInputNames.ContainerPort] = "8080", [PlanInputNames.HealthPath] = "/up" }, ignoreOrder: true);
    }

    [Fact]
    public void WhatWasGivenByItsName_Stays_HoweverItIsWritten()
    {
        var name = PlanInputNames.ContainerPort.ToUpperInvariant();
        var inputs = new Dictionary<string, string> { [name] = "3000" };

        PartInputs.AddTo(inputs, List);

        inputs.ShouldBe(new Dictionary<string, string> { [name] = "3000", [PlanInputNames.HealthPath] = "/up" }, ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AListThatSaysNothingOfThem_AddsNothing(bool isGiven)
    {
        var inputs = new Dictionary<string, string>();

        PartInputs.AddTo(inputs, isGiven ? [null, new AppPart { Name = "api", Public = true, HealthPath = " " }] : null);

        inputs.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(null, null, 8080, "/up")]
    [InlineData(3000, "/", 3000, "/")]
    public void WhatIsUsed_IsShownAtThePublicPart_AndNoOther(int? port, string page, int expectedPort, string expectedPage)
    {
        var shown = PartInputs.AsUsed(List, port, page);

        shown[0].ShouldBe(List[0]);
        (shown[1].Port, shown[1].HealthPath).ShouldBe((expectedPort, expectedPage));
    }
}
