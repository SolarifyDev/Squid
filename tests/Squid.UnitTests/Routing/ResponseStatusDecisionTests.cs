using System.Net;
using Squid.Api.Routing;
using Squid.Message.Response;

namespace Squid.UnitTests.Routing;

public class ResponseStatusDecisionTests
{
    public enum Body
    {
        Envelope,
        TypedEnvelope,
        NotAnEnvelope,
        Nothing
    }

    [Theory]
    [InlineData(false, 200, Body.Envelope, (HttpStatusCode)0, 200)]                                     // legacy success (code unset)
    [InlineData(false, 200, Body.TypedEnvelope, HttpStatusCode.OK, 200)]                                // legacy success
    [InlineData(false, 200, Body.Envelope, HttpStatusCode.BadRequest, 200)]                            // legacy validation error stays HTTP 200
    [InlineData(false, 200, Body.Envelope, HttpStatusCode.Unauthorized, 200)]
    [InlineData(false, 200, Body.Envelope, HttpStatusCode.Forbidden, 200)]
    [InlineData(false, 200, Body.Envelope, HttpStatusCode.NotFound, 200)]
    [InlineData(false, 200, Body.Envelope, HttpStatusCode.Conflict, 200)]
    [InlineData(false, 200, Body.Envelope, HttpStatusCode.RequestEntityTooLarge, 200)]
    [InlineData(false, 200, Body.Envelope, HttpStatusCode.InternalServerError, 200)]                   // legacy unhandled error stays HTTP 200
    [InlineData(false, 400, Body.NotAnEnvelope, (HttpStatusCode)0, 400)]                               // legacy model-binding ProblemDetails untouched
    [InlineData(true, 200, Body.Envelope, (HttpStatusCode)0, 200)]                                      // canonical success (code unset)
    [InlineData(true, 200, Body.TypedEnvelope, HttpStatusCode.OK, 200)]
    [InlineData(true, 200, Body.TypedEnvelope, HttpStatusCode.Created, 201)]                           // a handler answering Created makes a 201
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.BadRequest, 400)]
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.Unauthorized, 401)]
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.Forbidden, 403)]
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.NotFound, 404)]
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.Conflict, 409)]
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.RequestEntityTooLarge, 413)]
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.InsufficientStorage, 507)]
    [InlineData(true, 200, Body.Envelope, HttpStatusCode.InternalServerError, 500)]                    // canonical unhandled error
    [InlineData(true, 400, Body.NotAnEnvelope, (HttpStatusCode)0, 400)]                                // canonical ProblemDetails untouched
    [InlineData(true, 204, Body.Nothing, (HttpStatusCode)0, 204)]
    public void Decide(bool canonical, int currentStatus, Body body, HttpStatusCode envelopeCode, int expectedStatus)
    {
        ResponseStatusDecision.Decide(canonical, currentStatus, BuildBody(body, envelopeCode)).ShouldBe(expectedStatus);
    }

    private static object BuildBody(Body body, HttpStatusCode code) => body switch
    {
        Body.Envelope => new SquidResponse { Code = code },
        Body.TypedEnvelope => new SquidResponse<string> { Code = code, Data = "x" },
        Body.NotAnEnvelope => new Microsoft.AspNetCore.Mvc.ValidationProblemDetails(),
        _ => null
    };
}
