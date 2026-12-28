using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>A variable for one part of an app is another variable than the whole app's of the same name, and outlives its part without coming back unsaid.</summary>
public partial class AppVariableServiceTests
{
    private const string Worker = "worker";

    private void StoredFor(string part, string name, bool secret = true, int environment = EnvironmentId) => _stored.Add(new StoredAppVariable(_stored.Count + 1, name, secret, "stored", 0, [(VariableScopeType.Environment, environment.ToString())]) { Part = part });

    private Task<AppVariablePlan> PlanForPartsAsync(string[] parts, string[] added, params AppVariableModel[] given) => new AppVariableService(_data.Object, _scope.Object, _authorization.Object, _user.Object).PlanAsync(App, SpaceId, new PublishTarget(EnvironmentId, 9) { Parts = parts, NewParts = added }, given, CancellationToken.None);

    private Task<AppVariablePlan> PlanForPartsAsync(params AppVariableModel[] given) => PlanForPartsAsync(["api", Worker], [], given);

    private static string Said(AppVariablePlan plan) => string.Join(", ", plan.StoredForParts.Select(v => $"{v.Part}.{v.Name ?? "?"} {(v.Used ? "used" : "unused")}"));

    [Fact]
    public async Task TheSameNameForAnotherPart_IsAnotherVariable()
    {
        Stored("TOKEN", "whole app", false, EnvironmentId);
        StoredFor("api", "TOKEN");

        (await Should.ThrowAsync<AppVariableRefusedException>(() => PlanForPartsAsync(new AppVariableModel { Name = "TOKEN", Part = Worker }))).Reason.ShouldContain("'TOKEN' of the part 'worker' has no value yet");

        var plan = await PlanForPartsAsync(new AppVariableModel { Name = "TOKEN", Part = Worker, Generate = true }, new AppVariableModel { Name = "TOKEN", Part = "api" }, new AppVariableModel { Name = "TOKEN", Remove = true });

        plan.Variables.Select(v => (v.Part, v.Change)).ShouldBe([(Worker, AppVariableChange.Generate), ("api", AppVariableChange.Keep), (null, AppVariableChange.Remove)]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public async Task NoPart_IsTheWholeApp(string part) => (await PlanForPartsAsync(new AppVariableModel { Name = "A", Value = "x", Part = part })).Variables.Single().Part.ShouldBeNull();

    [Fact]
    public async Task OneNameTwiceForAPart_IsRefused()
    {
        (await Should.ThrowAsync<AppVariableRefusedException>(() => PlanForPartsAsync(new AppVariableModel { Name = "A", Value = "1", Part = Worker }, new AppVariableModel { Name = "a", Value = "2", Part = Worker }))).Reason.ShouldContain("'A' of the part 'worker' is given twice");
    }

    [Theory]
    [InlineData("mailer", "the parts of this app are api, worker. Name one of them, or leave the part out")]
    [InlineData("Worker", "a part's name has lower case letters")]
    [InlineData("a.b", "a part's name has lower case letters")]
    public async Task APartTheAppDoesNotHave_IsRefused_AndSaysWhatToDo(string part, string help)
    {
        (await Should.ThrowAsync<AppVariableRefusedException>(() => PlanForPartsAsync(new AppVariableModel { Name = "A", Value = "1", Part = part }))).Reason.ShouldContain(help);
    }

    [Fact]
    public async Task AnAppThatIsOneProgram_HasNoPartsToGiveAVariable()
    {
        (await Should.ThrowAsync<AppVariableRefusedException>(() => PlanAsync(new AppVariableModel { Name = "A", Value = "1", Part = Worker }))).Reason.ShouldContain("this app has no parts. Leave the part out");
    }

    // Whoever may not see the app does not learn its parts from the refusal.
    [Fact]
    public async Task ThePartsOfAnApp_AreNamedOnlyToWhoMaySeeIt()
    {
        _scope.Setup(s => s.EnsureAsync(It.IsAny<int>(), It.IsAny<IReadOnlyCollection<Squid.Message.Models.Authorization.ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("hidden"));

        await Should.ThrowAsync<InvalidOperationException>(() => PlanForPartsAsync(new AppVariableModel { Name = "A", Value = "1", Part = "mailer" }));
    }

    [Fact]
    public async Task ANameThatFitsWithoutThePart_ButNotWithIt_IsRefused()
    {
        var part = new string('p', PackagePart.MaxNameLength);

        AppVariableNames.Name(new string('A', AppVariableService.MaxPartNameLength), part).Length.ShouldBeLessThanOrEqualTo(200, "the column of a variable's name");

        (await PlanForPartsAsync([part], [], new AppVariableModel { Name = new string('A', AppVariableService.MaxPartNameLength), Value = "1", Part = part })).ChangesAnything.ShouldBeTrue();
        (await Should.ThrowAsync<AppVariableRefusedException>(() => PlanForPartsAsync([part], [], new AppVariableModel { Name = new string('A', AppVariableService.MaxPartNameLength + 1), Value = "1", Part = part }))).Reason.ShouldContain("at most 145 characters");
    }

    // parts now, new among them, whose variable is stored → what a person is told
    [Theory]
    [InlineData("api worker", "worker", "worker", "worker.TOKEN used")]
    [InlineData("api worker", "", "worker", "")]
    [InlineData("api mailer", "mailer", "worker", "worker.TOKEN unused")]
    [InlineData("", "", "worker", "worker.TOKEN unused")]
    public async Task AVariableThatOutlivedItsPart_IsNamed(string parts, string added, string stored, string said)
    {
        StoredFor(stored, "TOKEN");
        StoredFor(stored, "ELSEWHERE", environment: 6);

        var plan = await PlanForPartsAsync(parts.Split(' ', StringSplitOptions.RemoveEmptyEntries), added.Split(' ', StringSplitOptions.RemoveEmptyEntries));

        Said(plan).ShouldBe(said);
        plan.ChangesAnything.ShouldBeFalse("it is only said");
    }

    // Two rows whose names differ only by case, for different targets: one variable.
    [Fact]
    public async Task OneName_IsSaidOnce_HoweverItIsWritten()
    {
        StoredFor(Worker, "TOKEN", secret: false);
        StoredFor(Worker, "token");

        var said = await PlanForPartsAsync(["api", Worker], [Worker]);

        (said.StoredForParts.Single().Name, said.StoredForParts.Single().IsSensitive).ShouldBe(("TOKEN", true));
    }

    [Fact]
    public async Task OneTheRequestNames_IsNotSaidTwice()
    {
        StoredFor(Worker, "TOKEN");

        Said(await PlanForPartsAsync(["api", Worker], [Worker], new AppVariableModel { Name = "TOKEN", Part = Worker })).ShouldBeEmpty();
        Said(await PlanForPartsAsync(["api", "mailer"], [], new AppVariableModel { Name = "TOKEN", Part = Worker, Remove = true })).ShouldBeEmpty();
    }

    // Publishing goes on, and that there is something is still said.
    [Fact]
    public async Task WhoMayNotSeeVariables_HearsThatThereAreSome_NotWhich()
    {
        _maySee = false;
        StoredFor(Worker, "TOKEN");
        StoredFor(Worker, "OTHER", secret: false);
        StoredFor("gone", "OLD");

        var said = await PlanForPartsAsync(["api", Worker], [Worker]);

        Said(said).ShouldBe("worker.? used");
        said.StoredForParts.Single().IsSensitive.ShouldBeTrue();
    }

    [Fact]
    public async Task AnAppWithoutVariablesForParts_AsksForNoFurtherPermission()
    {
        Stored("A", "x", false, EnvironmentId);

        await PlanForPartsAsync(["api", Worker], [Worker]);

        _asked.ShouldBeEmpty();
    }

    // Those of a part that is gone reach nobody, so they are no reason to refuse a recipe that passes none.
    [Theory]
    [InlineData("api worker", true)]
    [InlineData("api mailer", false)]
    [InlineData("", false)]
    public async Task OnlyAVariableOfAPartTheAppHas_CountsAsOneItHas(string parts, bool has)
    {
        StoredFor(Worker, "TOKEN");

        var plan = await PlanForPartsAsync(parts.Split(' ', StringSplitOptions.RemoveEmptyEntries), []);

        (plan.HasAny, plan.HasAnyInEnvironment).ShouldBe((has, has));
        plan.PrefixesInEnvironment.ShouldBe(has ? [AppVariableNames.PartPrefix] : []);
    }

    [Theory]
    [InlineData(false, EnvironmentId, "")]
    [InlineData(true, EnvironmentId, "Squid.Publish.Env.")]
    [InlineData(true, EnvironmentId + 1, "")]
    public async Task WhatTheAppsStepsHaveToPassOn_IsSaid_ForThisEnvironment(bool stored, int environmentId, string prefixes)
    {
        if (stored) Stored("A", "x", false, environmentId);

        string.Join(' ', (await PlanForPartsAsync(["api", Worker], [])).PrefixesInEnvironment).ShouldBe(prefixes);
    }

    [Fact]
    public async Task WhatThisPublishAdds_HasToBePassedOnToo()
    {
        var plan = await PlanForPartsAsync(["api", Worker], [], new AppVariableModel { Name = "A", Value = "x" }, new AppVariableModel { Name = "B", Value = "y", Part = Worker }, new AppVariableModel { Name = "C", Value = "z", Part = Worker });

        plan.PrefixesInEnvironment.ShouldBe([AppVariableNames.Prefix, AppVariableNames.PartPrefix]);
    }

    [Theory]
    [InlineData("Squid.Publish.Env.TOKEN", null, "TOKEN")]
    [InlineData("Squid.Publish.Env.A.B", null, "A.B")]
    [InlineData("squid.publish.partenv.worker.TOKEN", "worker", "TOKEN")]
    [InlineData("Squid.Publish.PartEnv.worker.A.B", "worker", "A.B")]
    [InlineData("Squid.Publish.PartEnv.API.TOKEN", "api", "TOKEN")]
    [InlineData("Squid.Publish.PartEnv.worker", null, null)]
    [InlineData("Squid.Publish.PartEnv.worker.", null, null)]
    [InlineData("Squid.Publish.PartEnv..TOKEN", null, null)]
    [InlineData("Squid.Publish.Env.", null, null)]
    [InlineData("Squid.Publish.Input.hostPort", null, null)]
    [InlineData("TOKEN", null, null)]
    public void AStoredName_SaysWhoseItIs(string stored, string part, string variable) => AppVariableNames.Parse(stored).ShouldBe((part, variable));

    [Fact]
    public void TheNamesOfPartVariables_ArePinned() => AppVariableNames.Name("TOKEN", Worker).ShouldBe("Squid.Publish.PartEnv.worker.TOKEN", "stored variables have it");
}
