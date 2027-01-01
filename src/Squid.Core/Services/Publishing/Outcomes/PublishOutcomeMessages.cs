using System.Globalization;
using System.Net;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Outcomes;

/// <summary>
/// Reads the lines a container recipe's script reports its outcome with. An app's own build output reaches the same log and could print such a line, so nothing in one is
/// trusted: the port is a number, the host an IP address, the code one of the known ones and the detail a number, or the value is dropped.
/// </summary>
public static class PublishOutcomeMessages
{
    public const string ResultVerb = "publishResult";
    public const string FailureVerb = "publishFailure";

    /// <summary>The outcome the last such line gives; null when there is none. The last one counts, because the script reports after everything the app wrote.</summary>
    public static PublishOutcome Read(IServiceMessageParser parser, IEnumerable<string> logLines)
    {
        var message = parser.ParseMessages(logLines).LastOrDefault(m => m.Verb is ResultVerb or FailureVerb);

        if (message == null) return null;

        return message.Verb == ResultVerb ? Result(message) : Failure(message);
    }

    private static PublishOutcome Result(ParsedServiceMessage message)
    {
        var port = Number(message.GetAttribute("port"), 65535);

        return port is null or 0 ? null : new PublishOutcome { Port = port, Host = Address(message.GetAttribute("host")) };
    }

    private static PublishOutcome Failure(ParsedServiceMessage message)
    {
        var code = message.GetAttribute("code");
        var isOnlyPort = code == PublishFailureCodes.PortMismatch && message.GetAttribute("only") == "1";

        return new PublishOutcome
        {
            FailureCode = code != null && PublishFailureCodes.All.Contains(code) ? code : PublishFailureCodes.Unknown,
            FailureDetail = Detail(code, message.GetAttribute("detail")),
            IsOnlyPort = isOnlyPort,
            AskedPort = isOnlyPort && Number(message.GetAttribute("asked"), 65535) is > 0 and var asked ? asked : null
        };
    }

    private static string Detail(string code, string text) => code == PublishFailureCodes.ServerTooSmall ? Shortage(text) : Number(text, int.MaxValue)?.ToString(CultureInfo.InvariantCulture);

    private static string Shortage(string text) => text is PublishShortages.Memory or PublishShortages.Disk ? text : null;

    private static int? Number(string text, int max) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number <= max ? number : null;

    private static string Address(string text) => IPAddress.TryParse(text, out var address) ? address.ToString() : null;
}
