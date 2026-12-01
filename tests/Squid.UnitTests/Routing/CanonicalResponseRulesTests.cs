using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Squid.Api.Routing;
using Squid.Core.Services.Deployments.Environments.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Message.Contracts;
using Squid.Message.Response;

namespace Squid.UnitTests.Routing;

/// <summary>Decision tables of the canonical response rules (not found, created) and of the result filter that applies them, legacy routes included.</summary>
public class CanonicalResponseRulesTests
{
    private const string ProjectTemplate = "api/v2/projects/{id:int}";

    public enum Route { Legacy, Canonical, CanonicalCreate }

    public enum Outcome { Success, SuccessWithoutCode, FailedIds, NoFailedIds, Forbidden, Conflict, ServerError }

    public sealed class Created
    {
        public int Id { get; set; }
    }

    public sealed class Wrapped
    {
        public Created Environment { get; set; }
    }

    public sealed class Bulk : IReportsFailedIds
    {
        public List<int> FailIds { get; set; }
    }

    [Theory]
    [InlineData(Route.Legacy, Outcome.Success, 200, HttpStatusCode.OK, false)]
    [InlineData(Route.Legacy, Outcome.FailedIds, 200, HttpStatusCode.OK, false)]                // legacy bulk delete keeps its envelope
    [InlineData(Route.Legacy, Outcome.Forbidden, 200, HttpStatusCode.Forbidden, false)]
    [InlineData(Route.Canonical, Outcome.Success, 200, HttpStatusCode.OK, false)]
    [InlineData(Route.Canonical, Outcome.SuccessWithoutCode, 200, (HttpStatusCode)0, false)]
    [InlineData(Route.Canonical, Outcome.FailedIds, 404, HttpStatusCode.NotFound, false)]        // the addressed id was not found
    [InlineData(Route.Canonical, Outcome.NoFailedIds, 200, HttpStatusCode.OK, false)]
    [InlineData(Route.Canonical, Outcome.Forbidden, 403, HttpStatusCode.Forbidden, false)]
    [InlineData(Route.Canonical, Outcome.Conflict, 409, HttpStatusCode.Conflict, false)]
    [InlineData(Route.Canonical, Outcome.ServerError, 500, HttpStatusCode.InternalServerError, false)]
    [InlineData(Route.CanonicalCreate, Outcome.Success, 201, HttpStatusCode.Created, true)]
    [InlineData(Route.CanonicalCreate, Outcome.SuccessWithoutCode, 201, HttpStatusCode.Created, true)]
    [InlineData(Route.CanonicalCreate, Outcome.Forbidden, 403, HttpStatusCode.Forbidden, false)]    // a failed create is no 201 and has no Location
    [InlineData(Route.CanonicalCreate, Outcome.Conflict, 409, HttpStatusCode.Conflict, false)]
    [InlineData(Route.CanonicalCreate, Outcome.ServerError, 500, HttpStatusCode.InternalServerError, false)]
    public void ResultFilter_AppliesTheCanonicalRules_OnlyOnCanonicalRoutes(Route route, Outcome outcome, int expectedStatus, HttpStatusCode expectedEnvelopeCode, bool expectLocation)
    {
        var envelope = Envelope(outcome);
        var context = ResultContext(route, envelope);

        new RouteRoleResultFilter().OnResultExecuting(context);

        ((ObjectResult)context.Result).StatusCode.ShouldBe(route == Route.Legacy ? null : expectedStatus);
        envelope.Code.ShouldBe(expectedEnvelopeCode);
        context.HttpContext.Response.Headers.Location.ToString().ShouldBe(expectLocation ? "/base/api/v2/projects/42" : string.Empty);
    }

    [Theory]
    [InlineData(true, typeof(DeploymentEntityNotFoundException), HttpStatusCode.NotFound)]
    [InlineData(true, typeof(EnvironmentNotFoundException), HttpStatusCode.NotFound)]
    [InlineData(true, typeof(InvalidOperationException), HttpStatusCode.InternalServerError)]     // an unmarked exception keeps its mapping
    [InlineData(false, typeof(DeploymentEntityNotFoundException), HttpStatusCode.InternalServerError)]   // legacy keeps the table's mapping
    [InlineData(false, typeof(EnvironmentNotFoundException), HttpStatusCode.InternalServerError)]
    public void NotFoundException_Is404_OnlyOnACanonicalRoute(bool canonical, Type exceptionType, HttpStatusCode expected)
    {
        var httpContext = new DefaultHttpContext();
        var exception = exceptionType == typeof(DeploymentEntityNotFoundException) ? new DeploymentEntityNotFoundException("Project", 1) : exceptionType == typeof(EnvironmentNotFoundException) ? new EnvironmentNotFoundException(1) : new InvalidOperationException("x");

        httpContext.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(canonical ? [new CanonicalRouteMetadata("X_Y")] : []), "test"));

        NotFoundRule.ForException(httpContext, exception, HttpStatusCode.InternalServerError).ShouldBe(expected);
    }

    [Theory]
    [InlineData(typeof(Created), "/api/v2/projects/42")]   // the id is a property of the data
    [InlineData(typeof(Wrapped), "/api/v2/projects/42")]   // or of the one object the data wraps
    public void Location_ReadsTheRouteParametersFromTheResponseData(Type dataType, string expected)
    {
        object data = dataType == typeof(Created) ? new Created { Id = 42 } : new Wrapped { Environment = new Created { Id = 42 } };

        CreatedRule.Location(ProjectTemplate, data).ShouldBe(expected);
    }

    [Theory]
    [InlineData(typeof(Created), "id", true)]
    [InlineData(typeof(Wrapped), "id", true)]
    [InlineData(typeof(Created), "slug", false)]
    [InlineData(typeof(Bulk), "id", false)]
    public void PathTo_ResolvesOnlyADirectOrSinglyWrappedProperty(Type dataType, string parameter, bool resolves)
    {
        (CreatedRule.PathTo(dataType, parameter) != null).ShouldBe(resolves);
    }

    private static SquidResponse Envelope(Outcome outcome) => outcome switch
    {
        Outcome.Success => new SquidResponse<Created> { Code = HttpStatusCode.OK, Data = new Created { Id = 42 } },
        Outcome.SuccessWithoutCode => new SquidResponse<Created> { Data = new Created { Id = 42 } },
        Outcome.FailedIds => new SquidResponse<Bulk> { Code = HttpStatusCode.OK, Data = new Bulk { FailIds = [7] } },
        Outcome.NoFailedIds => new SquidResponse<Bulk> { Code = HttpStatusCode.OK, Data = new Bulk { FailIds = [] } },
        Outcome.Forbidden => new SquidResponse { Code = HttpStatusCode.Forbidden },
        Outcome.Conflict => new SquidResponse { Code = HttpStatusCode.Conflict },
        _ => new SquidResponse { Code = HttpStatusCode.InternalServerError }
    };

    private static ResultExecutingContext ResultContext(Route route, SquidResponse envelope)
    {
        var httpContext = new DefaultHttpContext();
        object[] metadata = route switch
        {
            Route.Legacy => [],
            Route.Canonical => [new CanonicalRouteMetadata("Projects_Delete")],
            _ => [new CanonicalRouteMetadata("Projects_Create", ProjectTemplate)]
        };

        httpContext.Request.PathBase = "/base";
        httpContext.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), "test"));

        var action = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());

        return new ResultExecutingContext(action, [], new OkObjectResult(envelope) { StatusCode = null }, controller: null);
    }
}
