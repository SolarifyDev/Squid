using System;
using Squid.Message.Constants.Events;
using Squid.Message.Enums.Events;

namespace Squid.UnitTests.Events;

public class EventCategoryRegistryTests
{
    [Fact]
    public void EveryEventCategory_HasANonEmptyDescriptor()
    {
        // Drift guard: a new EventCategory MUST come with a display name + message
        // template or the history UI can't render it.
        foreach (var category in Enum.GetValues<EventCategory>())
        {
            EventCategoryRegistry.Has(category).ShouldBeTrue(
                $"EventCategory.{category} has no EventCategoryRegistry descriptor — add its display name + message template.");

            var descriptor = EventCategoryRegistry.Describe(category);
            descriptor.DisplayName.ShouldNotBeNullOrWhiteSpace();
            descriptor.MessageTemplate.ShouldNotBeNullOrWhiteSpace();
        }
    }

    [Theory]
    [InlineData(EventCategory.DocumentCreated, "Document created")]
    [InlineData(EventCategory.DeploymentQueued, "Deployment queued")]
    [InlineData(EventCategory.DeploymentStarted, "Deployment started")]
    [InlineData(EventCategory.ManualInterventionRaised, "Manual intervention interruption raised")]
    [InlineData(EventCategory.DeploymentSucceeded, "Deployment succeeded")]
    [InlineData(EventCategory.DeploymentFailed, "Deployment failed")]
    [InlineData(EventCategory.DeploymentTimedOut, "Deployment timed out")]
    [InlineData(EventCategory.EnvironmentProtectionChanged, "Environment protection changed")]
    [InlineData(EventCategory.AgentPlanApplied, "Plan applied")]
    [InlineData(EventCategory.SpaceAgentPolicyChanged, "AI agent policy changed")]
    [InlineData(EventCategory.SecretKeptForPerson, "Secret kept for a person")]
    [InlineData(EventCategory.SecretRevealedToPerson, "Secret shown to a person")]
    [InlineData(EventCategory.TwoFactorPolicyChanged, "Two-factor authentication policy changed")]
    [InlineData(EventCategory.UserTwoFactorEnrolled, "Two-factor authentication enabled")]
    [InlineData(EventCategory.UserTwoFactorDisabled, "Two-factor authentication disabled")]
    [InlineData(EventCategory.UserTwoFactorReset, "Two-factor authentication reset")]
    [InlineData(EventCategory.UserRecoveryCodesRotated, "Recovery codes rotated")]
    [InlineData(EventCategory.UserRecoveryCodeUsed, "Recovery code used")]
    public void Describe_ReturnsExpectedDisplayName(EventCategory category, string expectedDisplayName)
    {
        EventCategoryRegistry.Describe(category).DisplayName.ShouldBe(expectedDisplayName);
    }

    [Fact]
    public void EnumValues_ArePinned_AndNotRenumbered()
    {
        // These are persisted as smallint — renumbering silently corrupts history.
        ((short)EventCategory.DocumentCreated).ShouldBe((short)1);
        ((short)EventCategory.DeploymentQueued).ShouldBe((short)10);
        ((short)EventCategory.DeploymentSucceeded).ShouldBe((short)16);
        ((short)EventCategory.DeploymentFailed).ShouldBe((short)17);
        ((short)EventCategory.DeploymentCanceled).ShouldBe((short)18);
        ((short)EventCategory.DeploymentTimedOut).ShouldBe((short)19);
        ((short)EventCategory.EnvironmentProtectionChanged).ShouldBe((short)24);
        ((short)EventCategory.AgentPlanApplied).ShouldBe((short)25);
        ((short)EventCategory.SpaceAgentPolicyChanged).ShouldBe((short)26);
        ((short)EventCategory.SecretKeptForPerson).ShouldBe((short)31);
        ((short)EventCategory.SecretRevealedToPerson).ShouldBe((short)32);
        ((short)EventCategory.TwoFactorPolicyChanged).ShouldBe((short)40);
        ((short)EventCategory.UserTwoFactorEnrolled).ShouldBe((short)41);
        ((short)EventCategory.UserTwoFactorDisabled).ShouldBe((short)42);
        ((short)EventCategory.UserTwoFactorReset).ShouldBe((short)43);
        ((short)EventCategory.UserRecoveryCodesRotated).ShouldBe((short)44);
        ((short)EventCategory.UserRecoveryCodeUsed).ShouldBe((short)45);
    }
}
