using System.Linq;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Interruptions;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Interruption;

namespace Squid.UnitTests.Services.Deployments.Interruptions;

/// <summary>
/// What an interruption read tells an agent (and anyone): the form's text and answers read off its controls, generically, so every form the
/// server builds carries them; who may answer by team name; and nothing new on an interruption without a form (the legacy answer is unchanged).
/// </summary>
public class InterruptionDtoMapperTests
{
    [Theory]
    [InlineData(InterruptionAccess.Denied, false, false)]
    [InlineData(InterruptionAccess.Unrestricted, true, false)]
    [InlineData(InterruptionAccess.TeamMember, true, false)]
    [InlineData(InterruptionAccess.AdministratorOverride, true, true)]
    public void ToDto_ShowsWhatTheCallerMayDo(InterruptionAccess access, bool canTakeResponsibility, bool isAdministratorOverride)
    {
        var dto = InterruptionDtoMapper.ToDto(new DeploymentInterruption { Id = 4, ServerTaskId = 9 }, access);

        dto.CanTakeResponsibility.ShouldBe(canTakeResponsibility);
        dto.IsAdministratorOverride.ShouldBe(isAdministratorOverride);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Proceed", false)]
    public void ToDto_CopiesTheInterruption_AndIsPendingUntilResolved(string resolution, bool isPending)
    {
        var interruption = new DeploymentInterruption { Id = 4, ServerTaskId = 9, InterruptionType = InterruptionType.GuidedFailure, StepName = "step", ActionName = "action", MachineName = "web-1", ResponsibleUserId = "7", ResponsibleTeamIds = "[3]", Resolution = resolution, FormJson = "{\"elements\":[]}" };

        var dto = InterruptionDtoMapper.ToDto(interruption, InterruptionAccess.Unrestricted);

        (dto.Id, dto.ServerTaskId, dto.InterruptionType, dto.StepName, dto.ActionName, dto.MachineName, dto.ResponsibleUserId, dto.ResponsibleTeamIds).ShouldBe((4, 9, InterruptionType.GuidedFailure, "step", "action", "web-1", "7", "[3]"));
        dto.IsPending.ShouldBe(isPending);
        dto.Form.ShouldNotBeNull();
    }

    private static DeploymentInterruption With(InterruptionForm form, string teams = null) => new() { Id = 1, ServerTaskId = 2, InterruptionType = InterruptionType.ManualIntervention, FormJson = form == null ? null : JsonSerializer.Serialize(form), ResponsibleTeamIds = teams };

    [Fact]
    public void AManualIntervention_CarriesItsInstructions_AndItsOptions()
    {
        var dto = InterruptionDtoMapper.ToDto(With(InterruptionFormBuilder.BuildManualInterventionForm("Check the dashboard, then proceed")), InterruptionAccess.Unrestricted);

        dto.Instructions.ShouldBe("Check the dashboard, then proceed");
        dto.Options.ShouldBe(["Proceed", "Abort"]);
    }

    [Fact]
    public void AGuidedFailure_CarriesItsGuidance_AndItsOptions()
    {
        var dto = InterruptionDtoMapper.ToDto(With(InterruptionFormBuilder.BuildGuidedFailureForm("Ship", "Run", "web-1", "exit code 2")), InterruptionAccess.Unrestricted);

        dto.Instructions.ShouldContain("exit code 2");
        dto.Options.ShouldBe(["Abort", "Retry", "Ignore", "Exclude Machine"]);
    }

    // Every option a form offers is an answer the server resolves: a button the outcome resolver does not know would abort silently.
    [Theory]
    [InlineData(InterruptionType.ManualIntervention)]
    [InlineData(InterruptionType.GuidedFailure)]
    public void EveryOfferedOption_ResolvesToItsOwnOutcome(InterruptionType type)
    {
        var form = type == InterruptionType.ManualIntervention ? InterruptionFormBuilder.BuildManualInterventionForm("x") : InterruptionFormBuilder.BuildGuidedFailureForm("s", "a", "m", "e");
        var options = InterruptionDtoMapper.ToDto(With(form), InterruptionAccess.Unrestricted).Options;

        options.Select(o => InterruptionFormBuilder.ResolveOutcome(type, new Dictionary<string, string> { ["Result"] = o })).Distinct().Count().ShouldBe(options.Count);
    }

    [Fact]
    public void WithoutAForm_NothingIsAdded()
    {
        var dto = InterruptionDtoMapper.ToDto(With(null), InterruptionAccess.Unrestricted);

        (dto.Instructions, dto.Options, dto.ResponsibleTeams).ShouldBe((null, null, null));
        JsonSerializer.Serialize(dto, new JsonSerializerOptions(JsonSerializerDefaults.Web)).ShouldNotContain("instructions");
    }

    [Fact]
    public void ResponsibleTeams_AreNamed_ADeletedOneByItsId()
    {
        var teams = InterruptionDtoMapper.ResponsibleTeamsOf(With(null, "3, 4"), new Dictionary<int, string> { [3] = "Ops" });

        teams.Select(t => (t.Id, t.Name)).ShouldBe([(3, "Ops"), (4, "Team 4")]);
        InterruptionDtoMapper.ResponsibleTeamsOf(With(null), new Dictionary<int, string>()).ShouldBeNull("an interruption without teams reads as it always did");
    }
}
