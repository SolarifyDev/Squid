using System.Text.Json;
using Squid.Core.Persistence.Entities.Publishing;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.Core.Services.Publishing.Advice.Failures;

internal interface IFailureAdviceService : IScopedDependency
{
    /// <summary>With the whole text that would be sent. Sends nothing.</summary>
    Task<FailureAdviceDto> GetAsync(GetFailureAdviceRequest request, CancellationToken ct);

    /// <summary>Keeps the question and answers at once; a server takes it from there. Sends nothing itself.</summary>
    Task<FailureAdviceDto> RequestAsync(RequestFailureAdviceCommand command, CancellationToken ct);

    Task<FailureAdviceDto> CancelAsync(CancelFailureAdviceCommand command, CancellationToken ct);
}

internal sealed class FailureAdviceService(IFailedPublishDataProvider failures, IFailureTextReader texts, IPackageAdviceStore store, IPackageAdviceDataProvider data, IPackageAdviceGate gate, IPackageAdviceQueue queue, IActingPersonReader people, PackageAdviceSetting setting) : IFailureAdviceService
{
    public async Task<FailureAdviceDto> GetAsync(GetFailureAdviceRequest request, CancellationToken ct)
    {
        var failed = await FindAsync(request.SpaceId, request.ProjectId, request.TaskId, ct).ConfigureAwait(false);
        var receiver = await gate.FindReceiverAsync(failed.App.SpaceId, ct).ConfigureAwait(false);
        var text = receiver == null ? null : await TryReadAsync(failed, ct).ConfigureAwait(false);
        var described = await DescribeAsync(failed, receiver, text, ct).ConfigureAwait(false);

        described.Text = text?.Text;

        return described;
    }

    public async Task<FailureAdviceDto> RequestAsync(RequestFailureAdviceCommand command, CancellationToken ct)
    {
        var person = people.Current(command.SpaceId.GetValueOrDefault());
        var failed = await FindAsync(person.SpaceId, command.ProjectId, command.TaskId, ct).ConfigureAwait(false);
        var receiver = await gate.FindReceiverAsync(person.SpaceId, ct).ConfigureAwait(false) ?? throw new PackageAdviceNotAvailableException();

        if (receiver != new AdviceReceiver(command.Provider, command.Model)) throw new PackageAdviceProviderChangedException();

        var text = await TryReadAsync(failed, ct).ConfigureAwait(false);

        if (text == null || !string.Equals(text.Sha256, command.TextSha256, StringComparison.OrdinalIgnoreCase)) throw new FailureAdviceTextChangedException();

        var (id, isNew) = await store.AskAsync(BuildAdvice(failed, person, receiver, text), setting, ct).ConfigureAwait(false);

        if (isNew) queue.Answer(id);

        return await DescribeAsync(failed, receiver, text, ct).ConfigureAwait(false);
    }

    public async Task<FailureAdviceDto> CancelAsync(CancelFailureAdviceCommand command, CancellationToken ct)
    {
        var failed = await FindAsync(command.SpaceId, command.ProjectId, command.TaskId, ct).ConfigureAwait(false);

        await store.CancelOfTaskAsync(failed.TaskId, ct).ConfigureAwait(false);

        var receiver = await gate.FindReceiverAsync(failed.App.SpaceId, ct).ConfigureAwait(false);
        var text = receiver == null ? null : await TryReadAsync(failed, ct).ConfigureAwait(false);

        return await DescribeAsync(failed, receiver, text, ct).ConfigureAwait(false);
    }

    private async Task<FailedPublish> FindAsync(int? spaceId, int projectId, int taskId, CancellationToken ct)
    {
        return await failures.FindAsync(spaceId.GetValueOrDefault(), projectId, taskId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("Failed publish", taskId);
    }

    private async Task<FailureText> TryReadAsync(FailedPublish failed, CancellationToken ct)
    {
        try
        {
            return await texts.ReadAsync(failed, ct).ConfigureAwait(false);
        }
        catch (FailureOutputUnreadableException)
        {
            return null;
        }
    }

    private static PackageAdvice BuildAdvice(FailedPublish failed, ActingPerson person, AdviceReceiver receiver, FailureText text) => new()
    {
        SpaceId = person.SpaceId,
        BuiltinPackageId = failed.Package.Id,
        PackageSha256 = failed.Package.Sha256,
        ServerTaskId = failed.TaskId,
        TextSha256 = text.Sha256,
        UserId = person.UserId,
        ApiKeyId = person.ApiKeyId,
        SignInVersion = person.SignInVersion,
        ProjectId = failed.App.Id,
        Provider = receiver.Provider,
        Model = receiver.Model,
        PromptVersion = FailurePrompt.Version
    };

    // Also asking and cancelling say what they are about: without the text, but with its fingerprint.
    private async Task<FailureAdviceDto> DescribeAsync(FailedPublish failed, AdviceReceiver receiver, FailureText text, CancellationToken ct)
    {
        var advice = await data.FindLastOfTaskAsync(failed.TaskId, ct).ConfigureAwait(false);

        return new FailureAdviceDto
        {
            Available = text != null,
            Provider = receiver?.Provider,
            Model = receiver?.Model,
            TextSha256 = text?.Sha256,
            Id = advice?.Id,
            Status = advice?.Status,
            ResultCode = advice?.ResultCode,
            Explanation = advice?.Explanation == null ? null : JsonSerializer.Deserialize<FailureExplanation>(advice.Explanation),
            Proposals = advice?.Proposals == null ? [] : JsonSerializer.Deserialize<List<PackageProposal>>(advice.Proposals),
            CreatedDate = advice?.CreatedDate,
            FinishedDate = advice?.FinishedDate
        };
    }
}
