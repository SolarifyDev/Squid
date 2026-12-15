using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Settings;

public interface IAssistantModelSettingsService : IScopedDependency
{
    Task<AssistantModelSettingsDto> GetAsync(CancellationToken ct);

    /// <summary>Saves the settings. Throws <c>AssistantModelSettingsInvalidException</c>, <c>AssistantModelKeyNeedsReentryException</c>, or <c>AssistantModelNotTestedException</c> when enabling without a passing test of exactly these settings.</summary>
    Task<AssistantModelSettingsDto> UpdateAsync(UpdateAssistantModelSettingsCommand command, CancellationToken ct);

    /// <summary>Tests the given (possibly unsaved) settings; a fully passing test is remembered by fingerprint so a matching save may enable the assistant.</summary>
    Task<AssistantModelConnectionTestResult> TestAsync(TestAssistantModelConnectionCommand command, CancellationToken ct);

    PagedResult<AssistantModelFormatDescriptor> DescribeFormatPage(PagedRequest page);
}
