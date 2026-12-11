using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Server;
using Squid.Message.Commands.Machine;

namespace Squid.Core.Services.Machines.Enrollment;

/// <summary>
/// The addresses of Squid an install command gives the target: the request's own, else the server's configuration (<c>ServerUrl:ExternalUrl</c>,
/// <c>ServerUrl:CommsUrl</c> or the polling port on the external host). Never the request's Host header: the target, not the caller, must reach it.
/// </summary>
public sealed class TargetEnrollmentServerAddresses(CreateTargetEnrollmentTicketCommand command, Squid.Message.Models.Server.ServerConfigurationDto configuration)
{
    public string ServerThumbprint => configuration.ServerThumbprint;

    public string ServerUrl() => Pick(command.ServerUrl, configuration.ServerUrl) ?? throw new TargetEnrollmentServerUrlMissingException("serverUrl", "ServerUrl:ExternalUrl");

    public string ServerCommsUrl() => Pick(command.ServerCommsUrl, configuration.CommsUrl) ?? throw new TargetEnrollmentServerUrlMissingException("serverCommsUrl", "ServerUrl:CommsUrl");

    private static string Pick(string given, string configured) => !string.IsNullOrWhiteSpace(given) ? given.Trim() : string.IsNullOrWhiteSpace(configured) ? null : configured.Trim();
}
