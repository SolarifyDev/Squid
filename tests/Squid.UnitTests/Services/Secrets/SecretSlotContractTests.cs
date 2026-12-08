using Squid.Core.Services.Secrets;
using Squid.Core.Settings.Secrets;
using Squid.Message.Constants;
using Squid.Message.Enums.Secrets;

namespace Squid.UnitTests.Services.Secrets;

public class SecretSlotContractTests
{
    // The web app serves this route and every link an agent hands a person points at it: changing it breaks both.
    [Fact]
    public void TheFillPage_IsSecretsSlashTheSlotId()
    {
        SecretSlotPages.FillPathTemplate.ShouldBe("/secrets/{0}");
        SecretSlotPages.FillUrl("https://squid.example/", "abc").ShouldBe("https://squid.example/secrets/abc");
        SecretSlotPages.FillUrl("", "abc").ShouldBe("/secrets/abc");
        SecretSlotPages.FillPath("a/b").ShouldBe("/secrets/a%2Fb");
    }

    [Fact]
    public void PersistedValues_AreNeverRenumbered()
    {
        ((short)SecretSlotState.Pending, (short)SecretSlotState.Filled, (short)SecretSlotState.Consumed).ShouldBe(((short)1, (short)2, (short)3));
        SecretSlotService.KdfScope.ShouldBe(-1005);
    }

    [Fact]
    public void Defaults_FifteenMinutes_PurgedAfterAPlanTokensLifetime_TwentyWaitingPerKey_FiftyPerPerson_TenSecondsToWait()
    {
        var setting = new SecretSlotSetting();

        (setting.Lifetime, setting.PurgeAfterExpiry, setting.MaxPendingPerKey, setting.MaxPendingPerUser, setting.FillWait).ShouldBe((TimeSpan.FromMinutes(15), new Squid.Core.Settings.Plans.PlanSetting().TokenLifetime, 20, 50, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void AGeneratedValuesId_IsTheSameForTheSamePlanOperationAndField_AndUnrelatedOtherwise()
    {
        var id = SecretSlotService.GeneratedId("plan-1", 0, "/body/a");

        id.ShouldStartWith(SecretSlotService.GeneratedIdPrefix);
        id.Length.ShouldBeLessThanOrEqualTo(64, "it fits secret_slot.id");
        SecretSlotService.GeneratedId("plan-1", 0, "/body/a").ShouldBe(id);
        new[] { SecretSlotService.GeneratedId("plan-2", 0, "/body/a"), SecretSlotService.GeneratedId("plan-1", 1, "/body/a"), SecretSlotService.GeneratedId("plan-1", 0, "/body/b") }.ShouldNotContain(id);
    }
}
