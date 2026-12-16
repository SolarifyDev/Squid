using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings.Exceptions;
using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Settings;

public sealed partial class AssistantModelSettingsService(IAssistantModelDataProvider dataProvider, IModelClientRegistry registry, IAssistantModelConnectionTester tester) : IAssistantModelSettingsService
{
    /// <summary>A test never waits longer than this for one request: a gateway may queue a request for minutes before the model starts.</summary>
    public const int MaxTestSeconds = 300;

    public async Task<AssistantModelSettingsDto> GetAsync(CancellationToken ct)
    {
        var stored = await dataProvider.GetAsync(ct).ConfigureAwait(false);

        return ToDto(stored ?? new AssistantModelSettings());
    }

    public async Task<AssistantModelSettingsDto> UpdateAsync(UpdateAssistantModelSettingsCommand command, CancellationToken ct)
    {
        var client = registry.Resolve(command.Format);
        var stored = await dataProvider.GetAsync(ct).ConfigureAwait(false);
        var endpoint = AssistantModelSettingsRules.NormalizeEndpoint(command.Endpoint);
        var apiKey = AssistantModelSettingsRules.ResolveKey(command.ApiKey, endpoint, stored);

        EnsureValid(client, endpoint, apiKey, command.Model, command.Options);
        EnsureTestedWhenEnabled(command.Enabled, client.Kind, BuildConnection(endpoint, apiKey, command.Model, command.Options), stored);

        await dataProvider.SaveAsync(BuildSettings(command, client.Kind, endpoint, apiKey), ct).ConfigureAwait(false);

        return await GetAsync(ct).ConfigureAwait(false);
    }

    public async Task<AssistantModelConnectionTestResult> TestAsync(TestAssistantModelConnectionCommand command, CancellationToken ct)
    {
        var client = registry.Resolve(command.Format);
        var stored = await dataProvider.GetAsync(ct).ConfigureAwait(false);
        var endpoint = AssistantModelSettingsRules.NormalizeEndpoint(command.Endpoint);
        var apiKey = AssistantModelSettingsRules.ResolveKey(command.ApiKey, endpoint, stored);

        var options = command.Options ?? stored?.ToOptions() ?? new AssistantModelOptions();

        EnsureValid(client, endpoint, apiKey, command.Model, options);

        var connection = BuildConnection(endpoint, apiKey, command.Model, options);
        var result = await tester.TestAsync(client, connection, ct).ConfigureAwait(false);

        if (result.Passed) await dataProvider.RecordTestPassedAsync(AssistantModelFingerprint.Compute(client.Kind, connection), ct).ConfigureAwait(false);

        return result;
    }

    public PagedResult<AssistantModelFormatDescriptor> DescribeFormatPage(PagedRequest page)
    {
        var all = registry.All.Select(c => c.Describe()).ToList();

        return new PagedResult<AssistantModelFormatDescriptor> { Items = all.Skip(page.Skip).Take(page.Take).ToList(), TotalCount = all.Count };
    }
}
