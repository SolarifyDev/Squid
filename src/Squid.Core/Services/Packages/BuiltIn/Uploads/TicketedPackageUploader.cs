using Squid.Core.Persistence.Db;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Enums.Events;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Models.Events;

namespace Squid.Core.Services.Packages.BuiltIn.Uploads;

public interface ITicketedPackageUploader : IScopedDependency
{
    /// <summary>
    /// Stores the uploaded file as a push of the package and version its ticket names, on behalf of the caller the ticket was issued to, once:
    /// the ticket must be signed by this server, live, issued to this caller and space, and not used; the file must be the size and SHA-256 it
    /// names. Everything a push checks is checked the same way. A failed upload gives the ticket back; the stored upload is recorded as an event
    /// of the original caller. Every refusal is a specific exception.
    /// </summary>
    Task<PushBuiltInPackageResponseData> UploadAsync(UploadPackageWithTicketCommand command, CancellationToken ct);
}

// Flat pipeline: each step enriches _ctx or throws its own exception.
internal sealed class TicketedPackageUploader(PackageUploadTicketCodec codec, IPackageUploadTicketUses uses, IBuiltInPackagePushService push, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, IRepository repository, IUnitOfWork unitOfWork, TimeProvider time = null) : ITicketedPackageUploader
{
    private UploadContext _ctx;

    public async Task<PushBuiltInPackageResponseData> UploadAsync(UploadPackageWithTicketCommand command, CancellationToken ct)
    {
        _ctx = new UploadContext(command);

        ReadTicket();
        EnsureIssuedToCaller();
        EnsureDeclaredSize();
        await TakeTicketAsync(ct).ConfigureAwait(false);
        await PushOrGiveBackAsync(ct).ConfigureAwait(false);
        await RecordUploadAsync(ct).ConfigureAwait(false);

        return _ctx.Pushed;
    }

    private void ReadTicket() => _ctx.Ticket = codec.Read(_ctx.Command.Ticket, (time ?? TimeProvider.System).GetUtcNow());

    private void EnsureIssuedToCaller() => PackageUploadTicketCodec.EnsureIssuedTo(_ctx.Ticket, currentUser.Id, _ctx.Command.SpaceId);

    // A client that announces the size refuses a different file before a byte is read; one that streams without announcing is checked as it reads.
    private void EnsureDeclaredSize()
    {
        if (_ctx.Command.DeclaredSizeBytes is { } declared && declared != _ctx.Ticket.SizeBytes)
            throw new PackageUploadSizeMismatchException(_ctx.Ticket.SizeBytes, declared);
    }

    private async Task TakeTicketAsync(CancellationToken ct)
    {
        if (!await uses.TryTakeAsync(_ctx.Ticket, ct).ConfigureAwait(false))
            throw new PackageUploadTicketUsedException();
    }

    // Any failure (a refused file, a lost connection) gives the ticket back, so the same file can be sent again while it lives.
    private async Task PushOrGiveBackAsync(CancellationToken ct)
    {
        try
        {
            await using var body = new TicketBoundUploadStream(_ctx.Command.Content, _ctx.Ticket.SizeBytes, _ctx.Ticket.Sha256);

            _ctx.Pushed = await push.PushAsync(BuildPush(body), ct).ConfigureAwait(false);
        }
        catch
        {
            await uses.ReleaseAsync(_ctx.Ticket, CancellationToken.None).ConfigureAwait(false);

            throw;
        }

        await uses.FinishAsync(_ctx.Ticket, CancellationToken.None).ConfigureAwait(false);
    }

    private PushBuiltInPackageCommand BuildPush(Stream body) => new()
    {
        SpaceId = _ctx.Ticket.SpaceId,
        PackageId = _ctx.Ticket.PackageId,
        Version = _ctx.Ticket.PackageVersion,
        Source = BuiltInPackageSource.Api,
        DeclaredSizeBytes = _ctx.Ticket.SizeBytes,
        Content = body
    };

    // The event names the caller the ticket was issued to, with the key and the entry (an AI agent's, through MCP) it asked with.
    private async Task RecordUploadAsync(CancellationToken ct)
    {
        var request = new RecordEventRequest { Category = EventCategory.DocumentCreated, SpaceId = _ctx.Ticket.SpaceId, DocumentId = _ctx.Pushed.Package?.Id, References = new DocumentEventReferences { DocumentType = "BuiltInPackage", Name = EventName(), DocumentId = _ctx.Pushed.Package?.Id } };

        await repository.InsertAsync(EventFactory.Build(request, currentUser, IssuedWith()), ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    private string EventName() => $"{_ctx.Pushed.Package?.PackageId} {_ctx.Pushed.Package?.Version} (uploaded with a one-time ticket{(_ctx.Pushed.Deduplicated ? "; the latest version already held it" : string.Empty)})";

    private RequestProvenance IssuedWith() => new(_ctx.Ticket.ApiKeyId == null ? EventIdentityEstablishedWith.SessionCookie : EventIdentityEstablishedWith.ApiKey, _ctx.Ticket.ApiKeyId, provenance.Current.UserAgent) { Origin = _ctx.Ticket.Origin };

    private sealed class UploadContext(UploadPackageWithTicketCommand command)
    {
        public UploadPackageWithTicketCommand Command { get; } = command;
        public PackageUploadTicketPayload Ticket { get; set; }
        public PushBuiltInPackageResponseData Pushed { get; set; }
    }
}
