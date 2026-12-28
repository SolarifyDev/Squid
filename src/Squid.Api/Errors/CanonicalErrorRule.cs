using System.Net;
using System.Reflection;
using Autofac.Core;
using Correlate;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Core;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Common.Exceptions;
using Squid.Message.Response;

namespace Squid.Api.Errors;

/// <summary>
/// The one status rule of canonical operations, the same over REST, MCP and the in-product assistant. An exception marked <see cref="IResourceNotFoundException"/> is 404, one marked
/// <see cref="IResourceConflictException"/> is 409, and a caller who is no member of the space they name gets 403, the same whether that space exists or not. Everything else keeps the mapping of
/// <see cref="SquidErrorResponses"/>, which is all a legacy route answers. A fault of the server (5xx) says only what Squid's own code said: the words of a database, a file system or a library
/// tell the reader nothing and can name what is inside, so they are in the log alone. Of a value the database refused it says what kind of value that was.
/// </summary>
public static class CanonicalErrorRule
{
    public const string UnexpectedError = "Squid ran into an unexpected error.";

    private static readonly HashSet<string> SquidAssemblies = new(new[] { typeof(CanonicalErrorRule), typeof(SquidModule), typeof(SquidResponse), typeof(CloudAuth.Aws.AwsEndpoints) }.Select(t => t.Assembly.GetName().Name), StringComparer.Ordinal);

    public static SquidResponse From(Exception exception)
    {
        var response = SquidErrorResponses.From(exception);

        response.Code = StatusFor(exception);

        if ((int)response.Code >= StatusCodes.Status500InternalServerError) response.Msg = FaultMessageFor(exception);

        return response;
    }

    // One of Squid's around another of Squid's says both, as everywhere else; one around a library's says only its own.
    private static string FaultMessageFor(Exception exception)
    {
        var fault = Unwrapped(exception);

        if (!IsWordedBySquid(fault)) return RefusedValueMessage(fault) ?? $"{UnexpectedError} Its log says more{UnderTheCorrelationId()}.";

        return fault.InnerException is { } inner && IsWordedBySquid(inner) ? $"{fault.Message} → {inner.Message}" : fault.Message;
    }

    // These only carry an exception from where it was thrown, and have nothing of their own to say. Any other library exception around one of Squid's is that library's fault to tell.
    private static Exception Unwrapped(Exception exception) => exception switch
    {
        TargetInvocationException { InnerException: { } inner } => Unwrapped(inner),
        DependencyResolutionException { InnerException: { } inner } => Unwrapped(inner),
        AggregateException { InnerExceptions: [var only] } => Unwrapped(only),
        _ => exception
    };

    // The source is the assembly whose code threw it; an exception that was made but never thrown has none.
    private static bool IsWordedBySquid(Exception exception) => exception.Source is { } source && SquidAssemblies.Contains(source);

    // The id the request's lines in the log carry, and its answer as a header. Outside a request there is none.
    private static string UnderTheCorrelationId() => new CorrelationContextAccessor().CorrelationContext?.CorrelationId is { Length: > 0 } id ? $", under the correlation id {id}" : string.Empty;

    // A value of the caller's that the database refused. Which table, column or rule it was is not told; the log has it, as two calls inside Squid can also meet in the first one.
    private static string RefusedValueMessage(Exception fault) => SayingOfRefusedValue(SqlStateOf(fault)) is { } saying ? $"{saying} Squid's log says more{UnderTheCorrelationId()}." : null;

    private static string SayingOfRefusedValue(string sqlState) => sqlState switch
    {
        PostgresErrorCodes.UniqueViolation => "Something with the same name or key already exists.",
        PostgresErrorCodes.StringDataRightTruncation => "One of the values is too long.",
        PostgresErrorCodes.ForeignKeyViolation => "It is still in use, or something it refers to no longer exists.",
        _ => null
    };

    private static string SqlStateOf(Exception fault) => (fault is DbUpdateException ? fault.InnerException : fault) is PostgresException refused ? refused.SqlState : null;

    public static HttpStatusCode StatusFor(Exception exception) => exception switch
    {
        CrossSpaceAccessDeniedException => HttpStatusCode.Forbidden,
        IResourceConflictException => HttpStatusCode.Conflict,
        IResourceNotFoundException => HttpStatusCode.NotFound,
        _ => SquidErrorResponses.StatusFor(exception)
    };
}
