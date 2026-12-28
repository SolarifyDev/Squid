using Autofac;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The parts of an app on the real schema: kept with the project in the transaction that rebuilds its steps, and only there. The recipe that can run parts is the test's own, as the ones Squid has cannot yet.</summary>
public partial class PublishPackageIntegrationTests
{
    private static readonly AppPart Api = new() { Name = "api", Dockerfile = "Dockerfile", Port = 8080, Public = true };
    private static readonly AppPart Worker = new() { Name = "worker", Command = "work --all" };

    private sealed class PartsRecipe : IDeployRecipe
    {
        public string Kind => "with-parts";

        public RecipeDeclaration Declaration { get; } = new() { ActionTypes = new DockerfileRecipe().Declaration.ActionTypes, TargetKinds = new DockerfileRecipe().Declaration.TargetKinds, Inputs = new DockerfileRecipe().Declaration.Inputs, PassesVariables = true, RunsParts = true };

        public RecipeMatch Match(PackageFacts facts) => new();

        public Task<DeploymentPlan> RenderAsync(RecipeRenderContext context, CancellationToken ct) => new DockerfileRecipe().RenderAsync(context, ct);
    }

    private Task<PublishPackageResponseData> PublishPartsAsync(Space space, string version, List<AppPart> parts, string recipe = "with-parts", List<AppVariableModel> variables = null, Action<PublishPackageCommand> answer = null)
    {
        var command = PublishCommand(space);
        command.Version = version;
        command.RecipeKind = recipe;
        command.Parts = parts;
        command.Variables = variables;
        answer?.Invoke(command);

        return Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None), b =>
        {
            b.RegisterType<PartsRecipe>().As<IDeployRecipe>();
            b.RegisterInstance(Mock.Of<IPersonBehindCall>(p => p.IsThere)).As<IPersonBehindCall>();
        });
    }

    private Task<List<Variable>> StoredForPartsAsync() => QueryAsync(r => r.QueryNoTracking<Variable>(v => v.Name.EndsWith("TOKEN")).ToListAsync());

    private Task<PublishPreviewDto> PreviewPartsAsync(Space space, string version, List<AppPart> parts)
    {
        var command = PublishCommand(space);
        command.Version = version;
        command.RecipeKind = "with-parts";
        command.Parts = parts;

        return Run<IPublishService, PublishPreviewDto>(p => p.PreviewAsync(command, CancellationToken.None), b => b.RegisterType<PartsRecipe>().As<IDeployRecipe>());
    }

    private async Task<IReadOnlyList<AppPart>> StoredPartsAsync(int projectId) => PublishedProjectMarker.TryParse((await ProjectAsync(projectId)).Json).Parts;

    [Fact]
    public async Task TheParts_StayWithTheApp_UntilSomebodyGivesOthers()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 4; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        var first = await PublishPartsAsync(space, "1.0.0", [Api, Worker]);
        (await StoredPartsAsync(first.ProjectId)).ShouldBe([Api, Worker]);

        (await PublishPartsAsync(space, "1.0.1", null)).ProcessUpdated.ShouldBeFalse();
        (await StoredPartsAsync(first.ProjectId)).ShouldBe([Api, Worker]);

        (await PublishPartsAsync(space, "1.0.2", [Api, Worker with { Command = "work" }])).ProcessUpdated.ShouldBeTrue();
        (await StoredPartsAsync(first.ProjectId))[1].Command.ShouldBe("work");

        await PublishPartsAsync(space, "1.0.3", []);
        (await StoredPartsAsync(first.ProjectId)).ShouldBeEmpty("it had parts, and whatever runs it next has to know that");
    }

    // The steps, the marker and the release are one transaction.
    [Fact]
    public async Task ARefusedChange_LeavesPartsStepsAndReleasesAsTheyWere()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");
        var app = await PublishPartsAsync(space, "1.0.0", [Api, Worker]);
        var before = await ProjectAsync(app.ProjectId);
        var steps = (await StepsAsync(before.DeploymentProcessId)).Select(s => s.Id).ToList();

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishPartsAsync(space, "1.0.0", [Api, Worker with { Command = "work" }]))).Reason.ShouldContain("new version");

        (await ProjectAsync(app.ProjectId)).Json.ShouldBe(before.Json);
        (await StepsAsync(before.DeploymentProcessId)).Select(s => s.Id).ShouldBe(steps);
    }

    // On the real rows: one name for the app and for two parts are three variables, and one that outlived its part is found again under its name.
    [Fact]
    public async Task VariablesOfAPart_AreTheirOwnRows_AndOutliveThePart()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 4; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        AppVariableModel For(string part, string value) => new() { Name = "TOKEN", Part = part, Value = value, IsSensitive = false };

        await PublishPartsAsync(space, "1.0.0", [Api, Worker], variables: [For(null, "all"), For("api", "one"), For("worker", "two")]);
        await PublishPartsAsync(space, "1.0.1", null, variables: [For("worker", "three")]);

        (await StoredForPartsAsync()).Select(v => (v.Name, v.Value)).ShouldBe([("Squid.Publish.Env.TOKEN", "all"), ("Squid.Publish.PartEnv.api.TOKEN", "one"), ("Squid.Publish.PartEnv.worker.TOKEN", "three")], ignoreOrder: true);

        await PublishPartsAsync(space, "1.0.2", [Api, Worker with { Name = "mailer" }]);
        (await StoredForPartsAsync()).Count.ShouldBe(3, "renaming a part moves and removes nothing");

        var back = await PreviewPartsAsync(space, "1.0.3", [Api, Worker]);
        back.StoredPartVariables.Select(v => (v.Part, v.Name, v.Used)).ShouldBe([("worker", "TOKEN", true)]);

        await PublishPartsAsync(space, "1.0.3", null, variables: [new AppVariableModel { Name = "TOKEN", Part = "worker", Remove = true }]);
        (await StoredForPartsAsync()).Select(v => v.Value).ShouldBe(["all", "one"], ignoreOrder: true);
    }

    [Fact]
    public async Task NoRecipeOfSquid_TakesPartsYet_AndNothingIsStored()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishPartsAsync(space, "1.0.0", [Api, Worker], null))).Reason.ShouldContain("leave the parts out");

        (await QueryAsync(r => r.QueryNoTracking<Project>(p => p.SpaceId == space.SpaceId).CountAsync())).ShouldBe(0);
    }
}
