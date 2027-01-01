using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>The repair of the port for apps whose project says nothing about it: Squid built them, or they were given a Dockerfile. Real PostgreSQL and permissions; the tests say what the server's script reported.</summary>
public partial class AppSetupIntegrationTests
{
    private const string BuiltPackage = "Fixed";

    private const string GivenDockerfile = "FROM busybox:1.36\nEXPOSE 3000\nCMD [\"httpd\", \"-f\"]\n";

    // What the project says itself would be the wrong answer: a port the script did not use.
    private static byte[] NodeApp(string more = null) => Zip([("package.json", """{"name":"fixed","scripts":{"start":"node server.js"}}"""), ("server.js", "require('http').createServer((q, s) => s.end('up')).listen(4000)"), .. more == null ? Array.Empty<(string, string)>() : [("main.txt", more)]]);

    private async Task<AppSetupState> BuiltAppRunAsync(bool isGivenADockerfile = false, int? port = null, bool withAStepOfAPerson = false)
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, BuiltPackage, "1.0.0", isGivenADockerfile ? Zip(("main.txt", "one")) : NodeApp());
        await PushAsync(world.SpaceId, BuiltPackage, "1.0.1", isGivenADockerfile ? Zip(("main.txt", "two")) : NodeApp("two"));

        var app = await AsAsync(world.Owner, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, Name = "Fixed", MachineId = world.MachineId, PackageId = BuiltPackage, Version = "1.0.0", Dockerfile = isGivenADockerfile ? GivenDockerfile : null })).Data);
        if (withAStepOfAPerson) await AddByHandAsync(app.ProjectId, isAction: false, isOff: false);

        var run = await StartAsync(world, change: c => (c.ProjectId, c.PackageId, c.Version, c.ContainerPort) = (app.ProjectId, BuiltPackage, "1.0.1", port));
        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, state.Run.ResultDetail);

        return state;
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(false, 3000)]
    [InlineData(true, null)]
    public async Task AnAppWhoseProjectNamesNoPort_IsPublishedAgainWithTheOneItListensOn(bool isGivenADockerfile, int? typed)
    {
        var first = await BuiltAppRunAsync(isGivenADockerfile, typed);
        var hostPort = await InputAsync(first, PlanInputNames.HostPort);

        await FailAsync(first, ListensOn("4000", asked: 3000));
        await GoOnAsync();

        var second = await StateAsync(first.Run.Id);
        (second.Run.Status, second.Attempt.Number).ShouldBe((AppSetupStatus.Waiting, 2), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await InputAsync(second, PlanInputNames.ContainerPort)).ShouldBe("4000");
        (await InputAsync(second, PlanInputNames.HostPort)).ShouldBe(hostPort, "where the app is reached stays");
        AppSetupProjection.Describe(second).Repairs.Select(r => (r.Changed, r.From, r.To)).ShouldBe([("container_port", "3000", "4000")]);
    }

    // The script knows what it used. The project's Dockerfile says 8080 here, and nobody typed a port.
    [Fact]
    public async Task ThePortTheScriptUsed_GoesBeforeWhatTheProjectSays()
    {
        var (_, state) = await PublishedAppRunAsync();

        await FailAsync(state, ListensOn("8080", asked: 5000));
        await GoOnAsync();

        AppSetupProjection.Describe(await StateAsync(state.Run.Id)).Repairs.Select(r => (r.From, r.To)).ShouldBe([("5000", "8080")]);
    }

    [Theory]
    [InlineData("the same answer a second time")]
    [InlineData("the port it was asked on")]
    [InlineData("a script that does not say what it used")]
    [InlineData("the steps of a person are kept")]
    [InlineData("a step that somebody added")]
    [InlineData("a recipe that takes no port")]
    public async Task WhatIsNotCertain_OrIsAPersons_IsNotRepaired_ForABuiltAppEither(string what)
    {
        var state = await BuiltAppRunAsync(withAStepOfAPerson: what == "a step that somebody added");

        if (what == "the same answer a second time")
        {
            await FailAsync(state, ListensOn("4000", asked: 3000));
            await GoOnAsync();
            state = await StateAsync(state.Run.Id);
        }

        if (what == "the steps of a person are kept") await SqlAsync($"UPDATE project SET json = replace(json, '\"planHash\"', '\"steps\":\"person\",\"planHash\"')");
        if (what == "a recipe that takes no port") await SqlAsync($"UPDATE project SET json = replace(json, '\"build\"', '\"static-site\"')");

        var before = await MadeAsync();
        await FailAsync(state, ListensOn(what == "the port it was asked on" ? "3000" : "4000", asked: what == "a script that does not say what it used" ? null : 3000));
        await GoOnAsync();

        var over = await StateAsync(state.Run.Id);
        (over.Run.Status, over.Run.ResultCode).ShouldBe((AppSetupStatus.Failed, PublishFailureCodes.PortMismatch), over.Run.ResultDetail);
        (await MadeAsync()).ShouldBe(before, "nothing is published once more");
    }
}
