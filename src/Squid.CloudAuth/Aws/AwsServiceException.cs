namespace Squid.CloudAuth.Aws;

/// <summary>AWS answered a call with an error code (e.g. <c>InvalidClientTokenId</c>, <c>AccessDenied</c>, <c>ResourceNotFoundException</c>).</summary>
public sealed class AwsServiceException(string operation, string code, string serviceMessage) : Exception($"An error occurred ({code}) when calling the {operation} operation: {serviceMessage}")
{
    public string Operation { get; } = operation;

    public string Code { get; } = code;

    public string ServiceMessage { get; } = serviceMessage;

    /// <summary>What the code means for the operator, e.g. which credential to fix.</summary>
    public string Explanation => AwsErrors.Explain(Code, ServiceMessage);
}
