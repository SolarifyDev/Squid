namespace Squid.Api.Mcp.Exceptions;

/// <summary>
/// A tool call's argument looks like a secret (a key, a token, a private key); nothing was sent. The value itself is never kept or logged, only where
/// it was and what it looked like.
/// </summary>
public sealed class SecretInPlainArgumentException : InvalidOperationException
{
    public const string ErrorKind = "SecretInPlainArgument";

    public SecretInPlainArgumentException(string tool, string argument, string looksLike) : base($"The argument at {argument} of {tool} looks like a secret ({looksLike}); a secret never goes in a tool argument")
    {
        Tool = tool;
        Argument = argument;
        LooksLike = looksLike;
    }

    public string Tool { get; }

    public string Argument { get; }

    public string LooksLike { get; }
}
