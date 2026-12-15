namespace Squid.Core.Services.Assistant.Settings.Exceptions;

/// <summary>The endpoint now has another origin than the one the stored key was entered for, so the key is not reused: it must be typed again.</summary>
public sealed class AssistantModelKeyNeedsReentryException() : InvalidOperationException("The API key must be entered again because the endpoint changed to another host")
{
    public const string ErrorKind = "AssistantModelKeyNeedsReentry";
}
