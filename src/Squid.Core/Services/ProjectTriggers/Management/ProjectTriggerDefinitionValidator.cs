using System.Text.Json;
using FluentValidation;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.ProjectTriggers.DeploymentTargets;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Management;

internal static class ProjectTriggerDefinitionValidator
{
    public static bool IsAvailable(IProjectTriggerRegistry registry, string triggerType, string actionType) =>
        registry.Capabilities.Contains(new ProjectTriggerCapability(triggerType, actionType));

    public static ProjectTriggerDefinition BuildDefinition(Project project, ProjectTriggerWriteCommand command)
    {
        if (string.IsNullOrWhiteSpace(command.Name) || command.Name.Trim().Length > 200)
            throw new ValidationException("A trigger name of at most 200 characters is required.");

        if (string.IsNullOrWhiteSpace(command.TriggerType) || command.TriggerType.Length > 64
            || string.IsNullOrWhiteSpace(command.ActionType) || command.ActionType.Length > 64)
            throw new ValidationException("Trigger and action types of at most 64 characters are required.");

        if (command.Configuration.ValueKind != JsonValueKind.Object)
            throw new ValidationException("A configuration object with schemaVersion 1 is required.");

        var rawJson = command.Configuration.GetRawText();

        if (string.Equals(command.TriggerType, ProjectTriggerTypes.DeploymentTarget, StringComparison.OrdinalIgnoreCase))
            rawJson = DeploymentTargetTriggerHandler.CanonicalizePropertyNames(rawJson);

        return new ProjectTriggerDefinition(
            project.Id, project.SpaceId, command.TriggerType, command.ActionType, rawJson);
    }

    public static async Task<TriggerResourceScope> ValidateScopeAsync(
        IProjectTriggerRegistry registry, ProjectTriggerDefinition definition, CancellationToken ct)
    {
        if (!IsAvailable(registry, definition.TriggerType, definition.ActionType))
            throw new ValidationException("This trigger type and action are not available.");

        ValidateConfiguration(definition.ConfigurationJson);

        return await ValidateHandlerScopeAsync(registry, definition, ct).ConfigureAwait(false);
    }

    public static bool SameConfiguration(string stored, JsonElement proposed)
    {
        try
        {
            using var document = JsonDocument.Parse(stored);

            return JsonElement.DeepEquals(document.RootElement, proposed);
        }
        catch (JsonException)
        {
            // Older jsonb payloads may exceed the current parser depth. A validated replacement repairs them.
            return false;
        }
    }

    private static void ValidateConfiguration(string configurationJson)
    {
        try
        {
            ProjectTriggerConfiguration.Validate(configurationJson);
        }
        catch (ArgumentException ex)
        {
            // The common schema guard emits fixed public messages, including the expected schema version.
            throw new ValidationException(ex.Message);
        }
    }

    private static async Task<TriggerResourceScope> ValidateHandlerScopeAsync(
        IProjectTriggerRegistry registry, ProjectTriggerDefinition definition, CancellationToken ct)
    {
        try
        {
            var handler = registry.Resolve(definition.TriggerType, definition.ActionType);

            return await handler.ValidateAsync(definition, ct).ConfigureAwait(false)
                ?? throw new ValidationException("No resource scope was provided.");
        }
        catch (ProjectTriggerConfigurationException ex)
        {
            throw new ValidationException(ex.Message);
        }
        catch (Exception ex) when (ex is ArgumentException or ValidationException or JsonException
            or KeyNotFoundException or FormatException)
        {
            // Handler errors may contain input or backend details. Do not expose either in responses or logs.
            throw new ValidationException("The configuration is invalid for the selected trigger and action.");
        }
    }
}
