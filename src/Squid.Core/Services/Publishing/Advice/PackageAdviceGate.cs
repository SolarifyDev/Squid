using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Persistence.Entities.Publishing;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;
using Squid.Message.Response;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>Whether a package may still be sent to a model. What let the question be asked is asked again before anything is sent: minutes, or a restart, may lie between.</summary>
internal interface IPackageAdviceGate : IScopedDependency
{
    /// <summary>The model as it is set up now, which is the one the person agreed to. Throws <c>AdviceFailedException</c> otherwise.</summary>
    Task<AdviceModel> EnsureAsync(PackageAdvice advice, CancellationToken ct);

    /// <summary>Where a question of the space would go; null when none can be asked.</summary>
    Task<AdviceReceiver> FindReceiverAsync(int spaceId, CancellationToken ct);
}

internal sealed class PackageAdviceGate(IActingPersonRunner people, ISpaceAgentPolicyService policies, IAssistantModelDataProvider models, IModelClientRegistry clients, IPackageAdviceDataProvider data) : IPackageAdviceGate
{
    private async Task<bool> IsOpenAsync(int spaceId, CancellationToken ct) => (await policies.GetAsync(spaceId, ct).ConfigureAwait(false)).AgentAccess != AgentAccess.Disabled;

    public async Task<AdviceReceiver> FindReceiverAsync(int spaceId, CancellationToken ct) => await IsOpenAsync(spaceId, ct).ConfigureAwait(false) ? await data.FindReceiverAsync(ct).ConfigureAwait(false) : null;

    public async Task<AdviceModel> EnsureAsync(PackageAdvice advice, CancellationToken ct)
    {
        await EnsurePersonMayAskAsync(advice, ct).ConfigureAwait(false);

        if (!await IsOpenAsync(advice.SpaceId, ct).ConfigureAwait(false)) throw new AdviceFailedException(PackageAdviceResultCodes.NotAvailable);

        var settings = await models.GetAsync(ct).ConfigureAwait(false);

        if (settings is not { Enabled: true }) throw new AdviceFailedException(PackageAdviceResultCodes.NotAvailable);
        if (PackageAdviceDataProvider.Of(settings.Endpoint, settings.Model) != new AdviceReceiver(advice.Provider, advice.Model)) throw new AdviceFailedException(PackageAdviceResultCodes.ProviderChanged);

        var options = settings.ToOptions();

        return new AdviceModel(clients.Resolve(settings.Format), new ModelConnection(settings.Endpoint, settings.ApiKey, settings.Model, null).WithOptions(options), AssistantModelOptionCatalog.Resolve(options).ContextWindowTokens);
    }

    private async Task EnsurePersonMayAskAsync(PackageAdvice advice, CancellationToken ct)
    {
        try
        {
            await people.RunAsync(new ActingPerson(advice.UserId, advice.SpaceId, advice.ApiKeyId, advice.SignInVersion), (mediator, token) => CheckAccessAsync(mediator, advice, token), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is ActingPersonLostException or PermissionDeniedException or CrossSpaceAccessDeniedException or IResourceNotFoundException)
        {
            throw new AdviceFailedException(PackageAdviceResultCodes.NotAvailable, ex);
        }
    }

    // With the permissions of the message the question was asked with.
    private static async Task<SquidResponse> CheckAccessAsync(IMediator mediator, PackageAdvice advice, CancellationToken ct)
    {
        if (advice.ServerTaskId is { } taskId)
            return await mediator.RequestAsync<CheckFailureAdviceAccessRequest, CheckFailureAdviceAccessResponse>(new CheckFailureAdviceAccessRequest { SpaceId = advice.SpaceId, ProjectId = advice.ProjectId.GetValueOrDefault(), TaskId = taskId }, ct).ConfigureAwait(false);

        return await mediator.RequestAsync<CheckPackageAdviceAccessRequest, CheckPackageAdviceAccessResponse>(new CheckPackageAdviceAccessRequest { SpaceId = advice.SpaceId, ProjectId = advice.ProjectId }, ct).ConfigureAwait(false);
    }
}
