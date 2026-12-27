using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.Errors;

namespace Squid.Api.Errors;

/// <inheritdoc cref="IRefusalReader"/>
public sealed class SquidRefusalReader : IRefusalReader
{
    public string Read(Exception exception)
    {
        var answer = SquidErrorResponses.From(exception);

        return IsMarked(exception) || (int)answer.Code < StatusCodes.Status500InternalServerError ? answer.Msg : null;
    }

    // As on canonical routes, which answer these with 404 and 409 whatever the mapping says.
    private static bool IsMarked(Exception exception) => exception is IResourceNotFoundException or IResourceConflictException;
}
