using Squid.Message.Models.Apps;

namespace Squid.Core.Services.Apps.Exceptions;

/// <summary>A version cannot be uploaded through the app. It does not say where else the package is used: the caller may not be allowed to see that.</summary>
public sealed class AppUploadRefusedException(string appName, string code) : InvalidOperationException($"{Describe(appName, code)}, so somebody who may edit packages has to upload it.")
{
    public string AppName { get; } = appName;

    /// <summary>One of <see cref="AppUploadRefusals"/>.</summary>
    public string Code { get; } = code;

    private static string Describe(string appName, string code)
    {
        return code == AppUploadRefusals.UsedElsewhere ? $"The package of {appName} is also used elsewhere" : $"{appName} has no single package of its own";
    }
}
