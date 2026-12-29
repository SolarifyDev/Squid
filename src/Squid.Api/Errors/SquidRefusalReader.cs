using Squid.Core.Services.Errors;

namespace Squid.Api.Errors;

/// <inheritdoc cref="IRefusalReader"/>
public sealed class SquidRefusalReader : IRefusalReader
{
    public string Read(Exception exception)
    {
        var answer = CanonicalErrorRule.From(exception);

        return (int)answer.Code < StatusCodes.Status500InternalServerError ? answer.Msg : null;
    }
}
