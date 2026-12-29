using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Publishing;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Packages.Reading.Exceptions;
using Squid.Core.Services.Publishing.Advice.Exceptions;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

internal interface IPackageAdviceService : IScopedDependency
{
    Task<PackageAdviceDto> GetAsync(GetPackageAdviceRequest request, CancellationToken ct);

    /// <summary>Keeps the question and answers at once; a server takes it from there. Sends nothing itself.</summary>
    Task<PackageAdviceDto> RequestAsync(RequestPackageAdviceCommand command, CancellationToken ct);

    Task<PackageAdviceDto> CancelAsync(CancelPackageAdviceCommand command, CancellationToken ct);
}

internal sealed class PackageAdviceService(IBuiltInFeedLocator feeds, IBuiltInPackageDataProvider packages, IPackageAdviceStore store, IPackageAdviceDataProvider data, IPackageAdviceGate gate, IPackageAdviceQueue queue, IActingPersonReader people, PackageAdviceSetting setting) : IPackageAdviceService
{
    public async Task<PackageAdviceDto> GetAsync(GetPackageAdviceRequest request, CancellationToken ct)
    {
        var package = await LoadPackageAsync(request.SpaceId.GetValueOrDefault(), request.PackageId, request.Version, ct).ConfigureAwait(false);

        return await DescribeAsync(package, ct).ConfigureAwait(false);
    }

    public async Task<PackageAdviceDto> RequestAsync(RequestPackageAdviceCommand command, CancellationToken ct)
    {
        var person = people.Current(command.SpaceId.GetValueOrDefault());
        var package = await LoadPackageAsync(person.SpaceId, command.PackageId, command.Version, ct).ConfigureAwait(false);

        if (!string.Equals(package.Sha256, command.PackageSha256, StringComparison.OrdinalIgnoreCase))
            throw new PackageContentChangedException(package.PackageId, package.Version);

        if (package.BlobDeletedDate != null)
            throw new BuiltInPackageNoLongerStoredException(package.PackageId, package.Version);

        var receiver = await FindReceiverAsync(person.SpaceId, ct).ConfigureAwait(false) ?? throw new PackageAdviceNotAvailableException();

        if (receiver != new AdviceReceiver(command.Provider, command.Model)) throw new PackageAdviceProviderChangedException();

        var (id, isNew) = await store.AskAsync(BuildAdvice(package, person, receiver, command.ProjectId), setting, ct).ConfigureAwait(false);

        if (isNew) queue.Answer(id);

        return await DescribeAsync(package, ct).ConfigureAwait(false);
    }

    public async Task<PackageAdviceDto> CancelAsync(CancelPackageAdviceCommand command, CancellationToken ct)
    {
        var package = await LoadPackageAsync(command.SpaceId.GetValueOrDefault(), command.PackageId, command.Version, ct).ConfigureAwait(false);

        await store.CancelAsync(package.Id, ct).ConfigureAwait(false);

        return await DescribeAsync(package, ct).ConfigureAwait(false);
    }

    private async Task<BuiltInPackage> LoadPackageAsync(int spaceId, string packageId, string version, CancellationToken ct)
    {
        var feed = await feeds.GetAsync(spaceId, ct).ConfigureAwait(false);

        return await packages.GetAsync(feed.Id, packageId ?? string.Empty, version ?? string.Empty, ct).ConfigureAwait(false) ?? throw new BuiltInPackageNotFoundException(feed.Id, packageId, version);
    }

    private async Task<AdviceReceiver> FindReceiverAsync(int spaceId, CancellationToken ct) => await gate.IsOpenAsync(spaceId, ct).ConfigureAwait(false) ? await data.FindReceiverAsync(ct).ConfigureAwait(false) : null;

    private static PackageAdvice BuildAdvice(BuiltInPackage package, ActingPerson person, AdviceReceiver receiver, int? projectId) => new()
    {
        SpaceId = person.SpaceId,
        BuiltinPackageId = package.Id,
        PackageSha256 = package.Sha256,
        UserId = person.UserId,
        ApiKeyId = person.ApiKeyId,
        SignInVersion = person.SignInVersion,
        ProjectId = projectId,
        Provider = receiver.Provider,
        Model = receiver.Model,
        PromptVersion = AdvicePrompt.Version
    };

    private async Task<PackageAdviceDto> DescribeAsync(BuiltInPackage package, CancellationToken ct)
    {
        var receiver = package.BlobDeletedDate == null ? await FindReceiverAsync(package.SpaceId, ct).ConfigureAwait(false) : null;
        var described = Describe(await data.FindLastAsync(package, ct).ConfigureAwait(false));

        described.Available = receiver != null;
        described.Provider = receiver?.Provider;
        described.Model = receiver?.Model;

        return described;
    }

    /// <summary>The question itself, without whether another can be asked.</summary>
    public static PackageAdviceDto Describe(PackageAdvice advice) => advice == null ? new PackageAdviceDto() : new PackageAdviceDto
    {
        Id = advice.Id,
        Status = advice.Status,
        ResultCode = advice.ResultCode,
        Proposals = advice.Proposals == null ? [] : JsonSerializer.Deserialize<List<PackageProposal>>(advice.Proposals),
        CreatedDate = advice.CreatedDate,
        FinishedDate = advice.FinishedDate
    };
}
