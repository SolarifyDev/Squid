namespace Squid.Core.Services.Publishing.Advice.Exceptions;

/// <summary>A question about a package ends without an answer. The code is one of <c>PackageAdviceResultCodes</c>, and all a person is told; what lies behind it is for the log.</summary>
public sealed class AdviceFailedException(string code, Exception inner = null) : InvalidOperationException($"The question about the package ended: {code}.", inner)
{
    public string Code { get; } = code;
}
