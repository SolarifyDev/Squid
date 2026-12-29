using System.Text.Json.Serialization;

namespace Squid.Message.Models.Apps;

/// <summary>The https address of an app, on a server that gives its apps one.</summary>
public class AppHttpsDto
{
    /// <summary>As <c>https://name.domain</c>.</summary>
    public string Address { get; set; }

    /// <summary>One of <see cref="AppHttpsStates"/>.</summary>
    public string State { get; set; }

    /// <summary>What happened and what helps, when it failed or will soon. The app is online at its other address all the same.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Message { get; set; }
}

public static class AppHttpsStates
{
    /// <summary>It is being set up: the certificate is not there yet.</summary>
    public const string Waiting = "waiting";

    public const string Ready = "ready";
    public const string Failed = "failed";
}

/// <summary>Why an app has no https address, besides what can go wrong with the certificate: that is one of <c>ServerHttpsProblems</c>.</summary>
public static class AppHttpsProblems
{
    /// <summary>Its container is not there under its name, or does not answer the web server.</summary>
    public const string AppNotThere = "app_not_there";

    /// <summary>The address works, and will stop to: less than a quarter of its certificate's time is left, and it should have been renewed long before.</summary>
    public const string CertificateEnding = "certificate_ending";
}
