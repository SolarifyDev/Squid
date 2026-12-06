namespace Squid.Message.Models.BuiltInPackages;

/// <summary>The caller a package upload ticket was issued to, as the upload endpoint authenticates it: the ticket's payload and the user's name.</summary>
public sealed record PackageUploadTicketCaller(PackageUploadTicketPayload Ticket, string UserName);
