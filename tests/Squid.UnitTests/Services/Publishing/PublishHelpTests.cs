using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using FluentValidation;
using FluentValidation.Results;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Plans.Previewers.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>Nobody may be left with a failure and nothing to do: what is added to the ways a publish can end needs its help here, or these fail.</summary>
public class PublishHelpTests
{
    private static List<string> Constants(Type type) => type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()).ToList();

    [Theory]
    [InlineData(typeof(PublishFailureCodes))]
    [InlineData(typeof(AppProblemCodes))]
    [InlineData(typeof(AppSetupResultCodes))]
    public void EveryCode_HasHelp(Type codes)
    {
        var all = Constants(codes);

        all.ShouldNotBeEmpty();
        all.Where(c => c != AppSetupResultCodes.Refused && !PublishHelp.Knows(c)).ShouldBeEmpty();
    }

    [Fact]
    public void ARefusal_HasNoHelpOfItsCode_ButOfItsReason()
    {
        PublishHelp.Knows(AppSetupResultCodes.Refused).ShouldBeFalse("its code says nothing about what helps");
        Constants(typeof(PublishRefusalReasons)).Where(r => !PublishHelp.KnowsReason(r)).ShouldBeEmpty();
    }

    // All that publishing refuses, taken from the code: the reason of each has help, here or as an end of its own.
    [Fact]
    public void EveryRefusalOfPublishing_HasHelp()
    {
        var refusals = typeof(PublishHelp).Assembly.GetTypes().Where(t => typeof(Exception).IsAssignableFrom(t) && !t.IsAbstract && !t.ContainsGenericParameters).Select(t => (Exception)RuntimeHelpers.GetUninitializedObject(t)).Where(ex => PublishPackagePreviewer.IsRefusal(ex) && ex is not (PermissionDeniedException or CrossSpaceAccessDeniedException or StepsChangedByHandException)).ToList();

        refusals.Count.ShouldBeGreaterThan(20);
        refusals.Select(ex => (Type: ex.GetType().Name, PublishRefusal.Of(ex).Reason)).Where(r => !PublishHelp.KnowsReason(r.Reason) && !PublishHelp.Knows(r.Reason)).ShouldBeEmpty();
    }

    [Fact]
    public void EveryHelp_IsWhole()
    {
        var (actions, whos) = (Constants(typeof(PublishHelpActions)), Constants(typeof(PublishHelpWho)));

        foreach (var (code, help) in PublishHelp.All)
        {
            help.Actions.ShouldNotBeEmpty(code);
            help.Actions.ShouldBeSubsetOf(actions, code);
            help.Actions.ShouldBeUnique(code);
            whos.ShouldContain(help.Who, code);
            (help.Fields ?? []).Where(f => !PublishRefusal.IsField(f)).ShouldBeEmpty(code);
            if (help.Repair != null) Constants(typeof(AppSetupRepairs)).ShouldContain(help.Repair, code);

            var needsFields = help.Actions.Any(a => a is PublishHelpActions.ChangeField or PublishHelpActions.Answer);
            if (code is not ("InputInvalid" or "ValidationFailed")) (help.Fields != null).ShouldBe(needsFields, code);
        }
    }

    // SquidWeb pins the same list in help.test.tsx. Whoever adds a code here writes its words there.
    [Fact]
    public void TheCodes_AreThoseThePageHasWordsFor()
    {
        new[] { typeof(PublishFailureCodes), typeof(AppProblemCodes), typeof(AppSetupResultCodes) }.SelectMany(Constants).Except([AppSetupResultCodes.Refused]).Order(StringComparer.Ordinal).ShouldBe(
        [
            "access_lost", "agent_too_old", "app_deleted", "build_failed", "build_too_long", "cancelled", "docker_unreachable", "error_status", "exited_at_start", "expired", "interrupted", "localhost_only", "no_answer", "no_docker", "out_of_memory", "package_scripts_not_run",
            "port_mismatch", "port_taken", "public_values_not_confirmed", "release_without_settings", "restart_loop", "server_too_small", "server_unreachable", "source_unusable", "steps_changed_by_hand", "superseded", "timed_out", "unexpected_error", "unknown", "waiting"
        ]);
    }

    // Trying again is an answer only when it can be over by then, or when something is done on the server first. Whoever adds one here decides that on purpose.
    [Fact]
    public void TryingAgain_IsTheOnlyHelp_OnlyForThese()
    {
        PublishHelp.All.Where(h => h.Help.Actions is [PublishHelpActions.Retry]).Select(h => $"{h.Code} {h.Help.Who}").Order(StringComparer.Ordinal).ShouldBe(
        [
            "Conflict publisher", "Rejected publisher", "agent_too_old server", "cancelled publisher", "docker_unreachable server", "expired publisher", "interrupted publisher", "no_docker server", "port_taken server",
            "server_not_usable server", "server_too_small server", "server_unreachable server", "superseded publisher", "timed_out publisher"
        ]);
    }

    public static TheoryData<Exception, string, string, string, string> Refusals => new()
    {
        { new PublishProjectNameConflictException("Shop"), "name_taken", "name", "change_field", "name" },
        { new PublishDefaultsMissingException("lifecycle", 1), "space_not_ready", null, "ask_admin", null },
        { new AppServerNotUsableException("web", "it is off"), "server_not_usable", null, "retry", null },
        { new AppServerChangeException("Shop"), "server_fixed", null, "new_app", null },
        { new AppAlreadyExistsException("shop", "Shop"), "app_exists", null, "new_version", null },
        { new AppUploadRefusedException("Shop", AppUploadRefusals.UsedElsewhere), "package_shared", null, "ask_admin", null },
        { new RecipeInputInvalidException("containerPort", "no number"), "InputInvalid", "containerPort", "change_field", "containerPort" },
        { new RecipeInputInvalidException("healthPath", "no page"), "InputInvalid", "healthPath", "change_field", "healthPath" },
        { new RecipeInputInvalidException("hostPort", "taken"), "InputInvalid", null, "open_deploy", null },
        { new AppVariableRefusedException("DATABASE_URL has no value"), "InputInvalid", "variables", "change_field", "variables" },
        { Invalid("ContainerPort"), "ValidationFailed", "containerPort", "change_field", "containerPort" },
        { Invalid("Variables[0].Value"), "ValidationFailed", "variables", "change_field", "variables" },
        { Invalid(""), "ValidationFailed", null, "open_deploy", null },
        { new PublishPackageReplacedException("shop", "1.0.0"), "Conflict", "packageSha256", "retry", null },
        { new DeploymentEntityNotFoundException("Environment", 5), "EnvironmentNotFound", null, "ask_admin", null },
        { new PublishEnvironmentNotAllowedException(5, "why"), "EnvironmentNotAllowedByLifecycle", null, "ask_admin", null },
        { new InvalidOperationException("something else"), "Rejected", null, "retry", null }
    };

    private static ValidationException Invalid(string property) => new([new ValidationFailure(property, "DATABASE_URL is wrong")]);

    [Theory]
    [MemberData(nameof(Refusals))]
    public void ARefusal_SaysWhatHelps(Exception refused, string reason, string field, string action, string helpField)
    {
        var refusal = PublishRefusal.Of(refused);
        var help = PublishHelp.ForRefusal(refusal.Reason, refusal.Field, isNewApp: false);

        (refusal.Reason, refusal.Field).ShouldBe((reason, field));
        help.Actions[0].ShouldBe(action);
        help.Fields.ShouldBe(helpField == null ? null : [helpField]);
        $"{refusal}".ShouldNotContain("DATABASE_URL", Case.Insensitive, "whoever sees the app may read this, and not every one of them its variables");
    }

    // An older server stored no reason, and a newer one may store one this does not know.
    [Theory]
    [InlineData(null)]
    [InlineData("something newer")]
    public void WithoutAReasonItKnows_ItSaysToTryAgain(string reason)
    {
        PublishHelp.ForRefusal(reason, null, isNewApp: true).Actions.ShouldBe(["retry"]);
        PublishHelp.For(reason).Actions.ShouldBe(["retry"]);
    }

    // With a second server that works, nobody has to wait until the first one is repaired. The server of an app that exists is fixed.
    [Theory]
    [InlineData(true, "change_field retry", "machineId", "publisher")]
    [InlineData(false, "retry", null, "server")]
    public void AServerThatCannotRunIt_IsAnsweredWithAnotherOne_OnlyForANewApp(bool isNewApp, string actions, string field, string who)
    {
        var help = PublishHelp.ForRefusal(PublishRefusalReasons.ServerNotUsable, null, isNewApp);

        (string.Join(' ', help.Actions), help.Fields?.Single(), help.Who).ShouldBe((actions, field, who));
        PublishHelp.ForRefusal(PublishRefusalReasons.PackageShared, null, isNewApp).Actions.ShouldBe(["ask_admin"], "every other reason is the same for both");
    }

    // The address may be right and its host away for a moment.
    [Fact]
    public void ASourceThatCannotBeUsed_MayBeTriedAgainAsItIs()
    {
        PublishHelp.For(AppSetupResultCodes.SourceUnusable).ShouldSatisfyAllConditions(h => h.Actions.ShouldBe(["change_field", "retry"]), h => h.Fields.ShouldBe(["sourceAddress"]));
    }

    // The same answer is given to many callers, and one of them changes its own.
    [Fact]
    public void WhatIsAnswered_IsNotTheTableItself()
    {
        PublishHelp.For(PublishFailureCodes.PortMismatch).Actions.Clear();
        PublishHelp.For(PublishFailureCodes.PortMismatch).Fields.Clear();

        PublishHelp.For(PublishFailureCodes.PortMismatch).ShouldSatisfyAllConditions(h => h.Actions.ShouldBe(["change_field"]), h => h.Fields.ShouldBe(["containerPort"]), h => h.Repair.ShouldBe("container_port"));
    }

    // Whoever adds a code says here whether an AI may be asked about it: yes only where the output tells more than Squid knows.
    [Fact]
    public void AnAiIsAskedOnlyAbout_WhatTheOutputMayTellMoreOf()
    {
        new[] { typeof(PublishFailureCodes), typeof(AppProblemCodes), typeof(AppSetupResultCodes) }.SelectMany(Constants).Where(PublishHelp.MayAskAi).Order(StringComparer.Ordinal).ShouldBe(["build_failed", "error_status", "exited_at_start", "no_answer", "restart_loop", "unknown"]);
        PublishHelp.MayAskAi(null).ShouldBeFalse();
        PublishHelp.MayAskAi("no_such_code").ShouldBeFalse();
    }

    [Fact]
    public void NoHelpOffersTheAi_ByItself() => PublishHelp.All.Where(h => h.Help.Actions.Contains(PublishHelpActions.AskAi)).ShouldBeEmpty("whether a model can be asked is not in the table");

    [Fact]
    public void TheOffer_StandsBesideTheLog()
    {
        var help = PublishHelp.For(PublishFailureCodes.ExitedAtStart);

        PublishHelp.OfferAi(help);

        help.Actions.ShouldBe([PublishHelpActions.ChangeField, PublishHelpActions.NewVersion, PublishHelpActions.AskAi, PublishHelpActions.OpenLog]);
        PublishHelp.For(PublishFailureCodes.ExitedAtStart).Actions.ShouldNotContain(PublishHelpActions.AskAi, "the table stays as it is");
    }
}
