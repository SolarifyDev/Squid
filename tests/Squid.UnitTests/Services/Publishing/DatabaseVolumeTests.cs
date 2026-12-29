using System.Linq;
using System.Text;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Pipeline.Phases;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Recipes;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Which volume with an app's database Squid believes a script to have, which it writes down beforehand, and what it tells the script.</summary>
public class DatabaseVolumeTests
{
    private const string Mine = "squid-shop-p7-e3-database-data";
    private const string Input = "Squid.Publish.Input.database";

    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    [Theory]
    [InlineData(Mine, "17", true)]
    [InlineData("squid-shop-p8-e3-database-data", "17", false)]
    [InlineData("squid-shop-p7-e4-database-data", "17", false)]
    [InlineData("squid-shop-p7-e3-files-1", "17", false)]
    [InlineData(Mine + "\nx", "17", false)]
    [InlineData("postgres-data", "17", false)]
    [InlineData(Mine, "x", false)]
    [InlineData(Mine, "", false)]
    public void OnlyTheVolumeOfThisApp_IsBelieved(string volume, string version, bool isBelieved)
    {
        var report = DatabaseReport.Read(new ServiceMessageParser(), ["log", $"##squid[databaseVolume volume=\"{B64(volume)}\" version=\"{B64(version)}\"]"], 7, 3);

        report.ShouldBe(isBelieved ? new DatabaseReport(Mine, 17) : null);
    }

    [Fact]
    public void WithoutALine_ThereIsNoReport()
    {
        DatabaseReport.Read(new ServiceMessageParser(), ["log"], 7, 3).ShouldBeNull();
        DatabaseReport.Read(new ServiceMessageParser(), null, 7, 3).ShouldBeNull();
    }

    private readonly Mock<IServerVolumeStore> _volumes = new();
    private readonly Mock<IPublishedProjectDataProvider> _projects = new();
    private readonly List<ServerVolume> _expected = [];

    private async Task<List<string>> ToldAsync(List<ServerVolume> known, string released = "postgresql", string releasedFor = "3", bool hasStep = true, bool isApp = true)
    {
        _volumes.Setup(v => v.FindDatabasesAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(known);
        _volumes.Setup(v => v.ExpectDatabaseAsync(It.IsAny<ServerVolume>(), It.IsAny<CancellationToken>())).Callback<ServerVolume, CancellationToken>((v, _) => _expected.Add(v)).Returns(Task.CompletedTask);

        var action = new DeploymentActionDto { Properties = hasStep ? [new DeploymentActionPropertyDto { PropertyName = SpecialVariables.Action.ScriptVariablesFilePrefix, PropertyValue = AppDatabase.PasswordPrefix }] : [] };
        var ctx = new DeploymentTaskContext
        {
            Project = new Project { Id = 7, SpaceId = 2, Name = "Shop", VariableSetId = 71, Json = isApp ? new PublishedProjectMarker("shop", "dockerfile", "h").ToJson() : "{}" },
            Deployment = new Deployment { EnvironmentId = 3 },
            Release = new Squid.Core.Persistence.Entities.Deployments.Release { Version = "1.0.0" },
            Steps = [new DeploymentStepDto { Actions = [action] }],
            Variables = [new VariableDto { Name = Input, Value = released, Scopes = [new VariableScopeDto { ScopeType = VariableScopeType.Environment, ScopeValue = releasedFor }] }]
        };
        ctx.AllTargetsContext.Add(new DeploymentTargetContext { Machine = new Machine { Id = 1, Name = "one" } });

        await new TellDatabasePhase(_volumes.Object, _projects.Object).ExecuteAsync(ctx, CancellationToken.None);

        return ctx.AllTargetsContext.SelectMany(t => t.EndpointVariables).Select(v => $"{v.Name["Squid.Publish.".Length..]}={v.Value}").ToList();
    }

    private static ServerVolume Row(int machineId, bool isMade, int environmentId = 3) => new() { MachineId = machineId, MachineName = "of\r\nfice", EnvironmentId = environmentId, Volume = Mine, IsMade = isMade };

    [Fact]
    public async Task TheFirstTime_ItIsWrittenDownBeforeTheRun_AsNotMadeYet()
    {
        (await ToldAsync([Row(1, true, environmentId: 4)])).ShouldBeEmpty();

        _expected.ShouldHaveSingleItem().ShouldSatisfyAllConditions(v => v.Volume.ShouldBe(Mine), v => v.IsMade.ShouldBeFalse(), v => v.Kind.ShouldBe("database"), v => (v.SpaceId, v.MachineId, v.ProjectId, v.EnvironmentId, v.AppName, v.MachineName).ShouldBe((2, 1, 7, 3, "Shop", "one")));
    }

    // A run that ended before it made one must not have the next one look for it.
    [Theory]
    [InlineData(1, true, "DatabaseVolume=" + Mine)]
    [InlineData(1, false, "")]
    [InlineData(9, true, "DatabaseElsewhere=of fice")]
    public async Task TheScript_IsToldOnlyOfOneThatWasMade(int machine, bool isMade, string told)
    {
        string.Join(' ', await ToldAsync([Row(machine, isMade)])).ShouldBe(told);
        _expected.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false, true, "postgresql", "3")]
    [InlineData(true, false, "postgresql", "3")]
    [InlineData(true, true, "", "3")]
    [InlineData(true, true, "postgresql", "4")]
    public async Task WhereNoneIsAskedFor_NothingIsWrittenDown(bool hasStep, bool isApp, string released, string releasedFor)
    {
        (await ToldAsync([Row(1, true)], released, releasedFor, hasStep, isApp)).ShouldBeEmpty();
        _expected.ShouldBeEmpty();
    }

    // Deployed by hand from a release that was saved before this environment got its database.
    [Fact]
    public async Task AReleaseThatDoesNotKnowOfTheDatabaseHere_IsStoppedBeforeItStartsTheAppWithout()
    {
        _projects.Setup(p => p.FindEnvironmentVariableValueAsync(71, Input, 3, It.IsAny<CancellationToken>())).ReturnsAsync("postgresql");

        (await Should.ThrowAsync<DeploymentValidationException>(() => ToldAsync([Row(1, true)], releasedFor: "4"))).Message.ShouldContain("version 1.0.0 does not start the app's database");
    }
}
