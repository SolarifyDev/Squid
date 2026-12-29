using Squid.Core.Persistence.Db;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using System.Text.RegularExpressions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Message.Commands.Apps;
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
    /// names, or, for a ticket that names no file, the size (within its limit) and SHA-256 the upload declares, sent from the signed-in session
    /// of the person the ticket was issued to. Everything a push checks is checked
    /// the same way. A failed upload gives the ticket back, recording why; the stored upload is recorded on the ticket and as an event of the
    /// original caller. Every refusal is a specific exception.
    /// </summary>
    Task<PushBuiltInPackageResponseData> UploadAsync(UploadPackageWithTicketCommand command, CancellationToken ct);

    /// <summary>
    /// The same for a ticket issued for an app, which <see cref="UploadAsync"/> refuses as this refuses any other. <paramref name="findPackageAsync"/> answers the package the app may upload to now, or
    /// throws why there is none: it is asked before a byte is read, and must still be the ticket's.
    /// </summary>
    Task<PushBuiltInPackageResponseData> UploadForAppAsync(UploadAppVersionWithTicketCommand command, Func<CancellationToken, Task<string>> findPackageAsync, CancellationToken ct);
}

// Flat pipeline: each step enriches _ctx or throws its own exception.
internal sealed class TicketedPackageUploader(PackageUploadTicketCodec codec, IPackageUploadTicketUses uses, IBuiltInPackagePushService push, ICurrentUser currentUser, IRequestProvenanceAccessor provenance, IRepository repository, IUnitOfWork unitOfWork, TimeProvider time = null) : ITicketedPackageUploader
{
    private UploadContext _ctx;

    public Task<PushBuiltInPackageResponseData> UploadAsync(UploadPackageWithTicketCommand command, CancellationToken ct) => UploadAsync(new UploadContext(command), ct);

    public Task<PushBuiltInPackageResponseData> UploadForAppAsync(UploadAppVersionWithTicketCommand command, Func<CancellationToken, Task<string>> findPackageAsync, CancellationToken ct)
    {
        return UploadAsync(new UploadContext(command) { ProjectId = command.ProjectId, FindPackageAsync = findPackageAsync }, ct);
    }

    private async Task<PushBuiltInPackageResponseData> UploadAsync(UploadContext context, CancellationToken ct)
    {
        _ctx = context;

        ReadTicket();
        EnsureIssuedToCaller();
        await CheckBeforeTakeAsync(ct).ConfigureAwait(false);
        await TakeTicketAsync(ct).ConfigureAwait(false);
        await PushOrGiveBackAsync(ct).ConfigureAwait(false);
        await RecordUploadAsync(ct).ConfigureAwait(false);

        return _ctx.Pushed;
    }

    private void ReadTicket() => _ctx.Ticket = codec.Read(_ctx.Command.Ticket, (time ?? TimeProvider.System).GetUtcNow());

    private void EnsureIssuedToCaller() => PackageUploadTicketCodec.EnsureIssuedTo(_ctx.Ticket, currentUser.Id, _ctx.Command.SpaceId, _ctx.ProjectId);

    // What can be refused before a byte is read (who sends it, what it declares, its announced size) is recorded on the ticket's status, so the
    // agent waiting on it can say why; the ticket is not taken and stays usable.
    private async Task CheckBeforeTakeAsync(CancellationToken ct)
    {
        try
        {
            EnsureOwnerSignedInForPage();
            await EnsurePackageOfAppAsync(ct).ConfigureAwait(false);
            ResolveExpectedFile();
            EnsureDeclaredSize();
        }
        catch (InvalidOperationException ex)
        {
            await uses.RecordRefusalAsync(_ctx.Ticket, FailureOf(ex), CancellationToken.None).ConfigureAwait(false);

            throw;
        }
    }

    // A ticket that names no file binds no digest: the ticket alone (seen by an AI agent) must not decide what is stored, so the upload must also
    // come from its owner's signed-in session. A ticket that names its file is bound by its digest and needs nothing more.
    private void EnsureOwnerSignedInForPage()
    {
        if (_ctx.Ticket.BindsFile) return;

        if (_ctx.Command.SessionUserId != _ctx.Ticket.UserId)
            throw new PackageUploadSignInRequiredException();
    }

    // What was asked when the ticket was issued may have changed since.
    private async Task EnsurePackageOfAppAsync(CancellationToken ct)
    {
        if (_ctx.FindPackageAsync == null) return;

        if (!string.Equals(await _ctx.FindPackageAsync(ct).ConfigureAwait(false), _ctx.Ticket.PackageId, StringComparison.OrdinalIgnoreCase))
            throw new PackageUploadTicketInvalidException();
    }

    // The file a ticket names, or, for one that names none, the file the page declares: the body is checked against it either way.
    private void ResolveExpectedFile()
    {
        if (_ctx.Ticket.BindsFile)
        {
            _ctx.ExpectedFile = (_ctx.Ticket.SizeBytes, _ctx.Ticket.Sha256);
            return;
        }

        _ctx.ExpectedFile = DeclaredFile(_ctx.Command);

        if (_ctx.ExpectedFile.SizeBytes > _ctx.Ticket.MaxSizeBytes)
            throw new PackageTooLargeException(_ctx.Ticket.MaxSizeBytes);
    }

    internal static (long SizeBytes, string Sha256) DeclaredFile(TicketedPackageUpload command)
    {
        if (command.FileSizeBytes is not > 0 || command.FileSha256 == null || !Sha256Hex.IsMatch(command.FileSha256.Trim()))
            throw new PackageUploadDeclarationMissingException();

        return (command.FileSizeBytes.Value, command.FileSha256.Trim().ToLowerInvariant());
    }

    private static readonly Regex Sha256Hex = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    // A client that announces the size refuses a different file before a byte is read; one that streams without announcing is checked as it reads.
    private void EnsureDeclaredSize()
    {
        if (_ctx.Command.DeclaredSizeBytes is { } declared && declared != _ctx.ExpectedFile.SizeBytes)
            throw new PackageUploadSizeMismatchException(_ctx.ExpectedFile.SizeBytes, declared);
    }

    private async Task TakeTicketAsync(CancellationToken ct)
    {
        if (!await uses.TryTakeAsync(_ctx.Ticket, ct).ConfigureAwait(false))
            throw new PackageUploadTicketUsedException();
    }

    // Any failure (a refused file, a lost connection) gives the ticket back with why, so the same file can be sent again while it lives.
    private async Task PushOrGiveBackAsync(CancellationToken ct)
    {
        try
        {
            await using var body = new TicketBoundUploadStream(_ctx.Command.Content, _ctx.ExpectedFile.SizeBytes, _ctx.ExpectedFile.Sha256);

            _ctx.Pushed = await PushAsync(BuildPush(body), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await uses.ReleaseAsync(_ctx.Ticket, FailureOf(ex), CancellationToken.None).ConfigureAwait(false);

            throw;
        }

        await uses.FinishAsync(_ctx.Ticket, _ctx.Pushed.Package, CancellationToken.None).ConfigureAwait(false);
    }

    private Task<PushBuiltInPackageResponseData> PushAsync(PushBuiltInPackageCommand command, CancellationToken ct) => _ctx.ProjectId == 0 ? push.PushAsync(command, ct) : push.PushAppVersionAsync(command, ct);

    internal const string BrokeOff = "The upload broke off before the whole file arrived; nothing was stored.";

    internal const string ServerFault = "Squid could not store the file (a server error); nothing was stored.";

    // What the ticket's status says about a failed upload: Squid's own refusal (one of its own exception types), never the text of any other
    // error (it may name internals).
    internal static string FailureOf(Exception exception) => exception switch
    {
        OperationCanceledException or IOException => BrokeOff,
        InvalidOperationException when IsSquids(exception) => exception.Message,
        _ => ServerFault
    };

    private static bool IsSquids(Exception exception) => exception.GetType().Namespace?.StartsWith("Squid.", StringComparison.Ordinal) == true;

    private PushBuiltInPackageCommand BuildPush(Stream body) => new()
    {
        SpaceId = _ctx.Ticket.SpaceId,
        PackageId = _ctx.Ticket.PackageId,
        Version = _ctx.Ticket.PackageVersion,
        Source = BuiltInPackageSource.Api,
        DeclaredSizeBytes = _ctx.ExpectedFile.SizeBytes,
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

    private sealed class UploadContext(TicketedPackageUpload command)
    {
        public TicketedPackageUpload Command { get; } = command;
        public int ProjectId { get; init; }
        public Func<CancellationToken, Task<string>> FindPackageAsync { get; init; }
        public PackageUploadTicketPayload Ticket { get; set; }
        public (long SizeBytes, string Sha256) ExpectedFile { get; set; }
        public PushBuiltInPackageResponseData Pushed { get; set; }
    }
}
