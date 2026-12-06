using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;
using Squid.Core.Services.Packages.BuiltIn.Uploads;
using Squid.Message.Constants;

namespace Squid.Api.Logging;

/// <summary>
/// Masks the credential a URL path carries in every log event, whoever writes it: the one-time ticket of a package upload URL
/// (<c>/api/v2/package-uploads/{ticket}</c>) and of the page a person uploads it on (<c>/uploads/{ticket}</c>, served by the bundled UI). ASP.NET Core's hosting log ("Request starting … {Path}") and Serilog's request log
/// (<c>{RequestPath}</c>) both write the path; the ticket would let anyone reading the log store the file it names. Any string property holding
/// such a path is rewritten with the segment as <see cref="Mask"/>, so the rendered message never holds it.
/// </summary>
public sealed class SensitivePathEnricher : ILogEventEnricher
{
    public const string Mask = "***";

    private static readonly string[] SensitivePrefixes = [$"{PackageUploadUrls.Path}/", PackageUploadPages.Prefix];

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            if (value is ScalarValue { Value: string text } && Holds(text)) logEvent.AddOrUpdateProperty(new LogEventProperty(name, new ScalarValue(Masked(text))));
        }
    }

    /// <summary><paramref name="text"/> with the segment after each sensitive prefix replaced by <see cref="Mask"/>.</summary>
    public static string Masked(string text) => SensitivePrefixes.Aggregate(text, (masked, prefix) => Regex.Replace(masked, $"{Regex.Escape(prefix)}[^/?#\\s\"']+", $"{prefix}{Mask}", RegexOptions.IgnoreCase));

    private static bool Holds(string text) => SensitivePrefixes.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));
}
