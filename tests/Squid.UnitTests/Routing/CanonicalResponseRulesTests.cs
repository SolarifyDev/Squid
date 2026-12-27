using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using Autofac.Core;
using FluentValidation;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Squid.Api.Errors;
using Squid.Api.Mcp;
using Squid.Api.Routing;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Settings.Authentication;
using Squid.Core.Services.Deployments.Environments.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.Packages.Storage.Exceptions;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Contracts;
using Squid.Message.Response;

namespace Squid.UnitTests.Routing;

/// <summary>Decision tables of the canonical response rules (not found, created) and of the result filter that applies them, legacy routes included.</summary>
public class CanonicalResponseRulesTests
{
    private const string ProjectTemplate = "api/v2/projects/{id:int}";

    public enum Route { Legacy, Canonical, CanonicalCreate, CanonicalNotFoundWhenNull }

    public enum Outcome { Success, SuccessWithoutCode, FailedIds, NoFailedIds, NullData, Forbidden, Conflict, ServerError }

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
    [InlineData(Route.Legacy, Outcome.NullData, 200, HttpStatusCode.OK, false)]                     // legacy keeps answering an empty success
    [InlineData(Route.Canonical, Outcome.NullData, 200, HttpStatusCode.OK, false)]                  // undeclared: no data may mean "not ready yet"
    [InlineData(Route.CanonicalNotFoundWhenNull, Outcome.NullData, 404, HttpStatusCode.NotFound, false)]
    [InlineData(Route.CanonicalNotFoundWhenNull, Outcome.Success, 200, HttpStatusCode.OK, false)]
    [InlineData(Route.CanonicalNotFoundWhenNull, Outcome.Forbidden, 403, HttpStatusCode.Forbidden, false)]   // a failure keeps its own status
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
    [InlineData(typeof(DeploymentEntityNotFoundException), HttpStatusCode.NotFound)]
    [InlineData(typeof(EnvironmentNotFoundException), HttpStatusCode.NotFound)]
    [InlineData(typeof(PackageStoreNameConflictException), HttpStatusCode.Conflict)]
    [InlineData(typeof(OctopusImportSessionStateTransitionException), HttpStatusCode.Conflict)]
    [InlineData(typeof(UnmappedConflict), HttpStatusCode.Conflict)]
    [InlineData(typeof(CrossSpaceAccessDeniedException), HttpStatusCode.Forbidden)]
    [InlineData(typeof(InvalidOperationException), HttpStatusCode.InternalServerError)]     // an unmarked exception keeps its mapping
    public void AnException_IsItsCanonicalStatus_TheSameForAnAgent(Type exceptionType, HttpStatusCode expected)
    {
        var exception = ExceptionOf(exceptionType);

        CanonicalErrorRule.From(exception).Code.ShouldBe(expected);
        McpToolResults.Error(exception).StructuredContent!.Value.GetProperty("code").GetInt32().ShouldBe((int)expected);
    }

    private const string Ours = "Authentication:Jwt:SymmetricKey is not configured";
    private const string Neutral = "Squid ran into an unexpected error. Its log says more.";

    // A fault keeps the sentence Squid's own code wrote for it, and nothing of what a library said.
    [Theory]
    [InlineData("ours", Ours)]
    [InlineData("ours, thrown again over an await", Ours)]
    [InlineData("theirs", Neutral)]
    [InlineData("theirs, thrown again over an await", Neutral)]
    [InlineData("ours around theirs", "The package could not be read")]
    [InlineData("ours around ours", "The package could not be read → " + Ours)]
    [InlineData("theirs around ours", Neutral)]
    [InlineData("a wrapper around ours: reflection", Ours)]
    [InlineData("a wrapper around ours: the container", Ours)]
    [InlineData("a wrapper around ours: a task", Ours)]
    [InlineData("wrappers in wrappers around ours", Ours)]
    [InlineData("a wrapper around ours around theirs", "The package could not be read")]
    [InlineData("a wrapper around theirs", Neutral)]
    [InlineData("several at once", Neutral)]
    [InlineData("never thrown", Neutral)]
    [InlineData("another assembly whose name starts like ours", Neutral)]
    public async Task AFault_SaysOnlyWhatSquidSaid(string whose, string expected)
    {
        var exception = whose switch
        {
            "ours" => Thrown(ThrowOurs),
            "ours, thrown again over an await" => await ThrownOverAnAwaitAsync(ThrowOurs),
            "theirs" => Thrown(ThrowTheirs),
            "theirs, thrown again over an await" => await ThrownOverAnAwaitAsync(ThrowTheirs),
            "ours around theirs" => OursAround(Thrown(ThrowTheirs)),
            "ours around ours" => OursAround(Thrown(ThrowOurs)),
            "theirs around ours" => new IOException("secret.txt", Thrown(ThrowOurs)) { Source = "System.Private.CoreLib" },
            "a wrapper around ours: reflection" => new TargetInvocationException(Thrown(ThrowOurs)),
            "a wrapper around ours: the container" => new DependencyResolutionException("secret.txt", Thrown(ThrowOurs)),
            "a wrapper around ours: a task" => Thrown(() => Task.Run(ThrowOurs).Wait()),
            "wrappers in wrappers around ours" => new AggregateException(new DependencyResolutionException("secret.txt", new TargetInvocationException(Thrown(ThrowOurs)))),
            "a wrapper around ours around theirs" => new TargetInvocationException(OursAround(Thrown(ThrowTheirs))),
            "a wrapper around theirs" => new TargetInvocationException(Thrown(ThrowTheirs)),
            "several at once" => new AggregateException(Thrown(ThrowOurs), Thrown(ThrowTheirs)),
            "never thrown" => new InvalidOperationException("secret.txt"),
            _ => new InvalidOperationException("secret.txt") { Source = "Squid.CoreExtras" }
        };

        var before = SquidErrorResponses.From(exception);
        var answer = CanonicalErrorRule.From(exception);

        answer.Msg.ShouldBe(expected);
        (answer.Code, answer.ErrorKind).ShouldBe((before.Code, before.ErrorKind), "only the text is another");
        McpToolResults.Error(exception).StructuredContent!.Value.GetProperty("msg").GetString().ShouldBe(expected);
    }

    // The caller can put these right, so they are told what is wrong with what they sent, and nothing of where it was to go.
    [Theory]
    [InlineData("23505", "Something with the same name or key already exists. Squid's log says more.")]
    [InlineData("22001", "One of the values is too long. Squid's log says more.")]
    [InlineData("23503", "It is still in use, or something it refers to no longer exists. Squid's log says more.")]
    [InlineData("42P01", Neutral)]
    [InlineData("22021", Neutral)]
    public void AValueTheDatabaseRefused_IsToldByItsKind_AndNamesNothingInside(string sqlState, string expected)
    {
        var bare = Refused(sqlState);
        var saved = new DbUpdateException("An error occurred while saving secret_table", bare);

        foreach (var exception in new Exception[] { bare, saved, new TargetInvocationException(saved), new AggregateException(bare) })
        {
            var answer = CanonicalErrorRule.From(exception);

            (answer.Code, answer.Msg, answer.ErrorKind).ShouldBe((HttpStatusCode.InternalServerError, expected, null));
        }

        CanonicalErrorRule.From(new IOException("secret.txt", bare)).Msg.ShouldBe(Neutral, "no save, so not known to be about what was sent");
        SquidErrorResponses.From(saved).Msg.ShouldContain("secret_table", customMessage: "an older route answers as it did");
    }

    [Fact]
    public void AFaultReader_SaysTheSame_AndNothingOfARefusal()
    {
        var reader = new SquidFaultReader();

        reader.Read(Refused("23505")).ShouldStartWith("Something with the same name or key already exists.");
        reader.Read(Thrown(ThrowTheirs)).ShouldBe(Neutral);
        reader.Read(new UnauthorizedAccessException("Sign in")).ShouldBeNull();
        reader.Read(new UnmappedConflict()).ShouldBeNull();
    }

    private static PostgresException Refused(string sqlState) => new("secret_table refused it", "ERROR", "ERROR", sqlState, constraintName: "ix_secret_table_name", tableName: "secret_table");

    // A refusal is no fault: whoever threw it, its text is what the caller has to put right.
    [Fact]
    public void ARefusal_KeepsTheWordsOfALibrary()
    {
        var validator = new InlineValidator<Created>();
        validator.RuleFor(c => c.Id).GreaterThan(0);
        var validation = Thrown(() => validator.ValidateAndThrow(new Created()));
        var around = new UnauthorizedAccessException("Sign in", Thrown(ThrowTheirs));

        validation.Source.ShouldBe("FluentValidation");
        CanonicalErrorRule.From(validation).Msg.ShouldContain("must be greater than '0'");
        CanonicalErrorRule.From(around).Msg.ShouldContain("secret.txt");
    }

    // An older route answers as it always did.
    [Fact]
    public void AFault_OnALegacyRoute_KeepsItsText() => SquidErrorResponses.From(Thrown(ThrowTheirs)).Msg.ShouldContain("secret.txt");

    private static void ThrowOurs() => JwtDerivedKey.Derive(null, "test");

    private static void ThrowTheirs() => File.ReadAllText("/no-such-folder/secret.txt");

    private static Exception OursAround(Exception inner) => new InvalidOperationException("The package could not be read", inner) { Source = "Squid.Core" };

    private static async Task<Exception> ThrownOverAnAwaitAsync(Action act)
    {
        try { await Task.Run(async () => { await Task.Yield(); act(); }); }
        catch (Exception exception) { return exception; }

        throw new ShouldAssertException("nothing was thrown");
    }

    private static Exception Thrown(Action act)
    {
        try { act(); }
        catch (Exception exception) { return exception; }

        throw new ShouldAssertException("nothing was thrown");
    }

    private static Exception ExceptionOf(Type type) => type.Name switch
    {
        nameof(DeploymentEntityNotFoundException) => new DeploymentEntityNotFoundException("Project", 1),
        nameof(EnvironmentNotFoundException) => new EnvironmentNotFoundException(1),
        nameof(PackageStoreNameConflictException) => new PackageStoreNameConflictException("x"),
        nameof(CrossSpaceAccessDeniedException) => new CrossSpaceAccessDeniedException(1, 2),
        nameof(UnmappedConflict) => new UnmappedConflict(),
        nameof(OctopusImportSessionStateTransitionException) => new OctopusImportSessionStateTransitionException(OctopusImportSessionState.Uploaded, OctopusImportSessionState.Uploaded),
        _ => new InvalidOperationException("x")
    };

    [Theory]
    [InlineData(typeof(Created), "/api/v2/projects/42")]   // the id is a property of the data
    [InlineData(typeof(Wrapped), "/api/v2/projects/42")]   // or of the one object the data wraps
    public void Location_ReadsTheRouteParametersFromTheResponseData(Type dataType, string expected)
    {
        object data = dataType == typeof(Created) ? new Created { Id = 42 } : new Wrapped { Environment = new Created { Id = 42 } };

        CreatedRule.Location(ProjectTemplate, data).ShouldBe(expected);
    }

    [Theory]
    [InlineData(typeof(Created), "id", "Id")]
    [InlineData(typeof(Wrapped), "id", "Environment.Id")]
    [InlineData(typeof(TwoDeep), "id", "LifecyclePhase.Lifecycle.Id")]              // e.g. { lifecyclePhase: { lifecycle: { id } } }
    [InlineData(typeof(ThreeDeep), "id", "Outer.LifecyclePhase.Lifecycle.Id")]      // the deepest wrap allowed
    [InlineData(typeof(FourDeep), "id", null)]                                     // past MaxWrapDepth
    [InlineData(typeof(Ambiguous), "id", null)]                                    // two objects at the shallowest level carry it
    [InlineData(typeof(ShallowWins), "id", "Id")]                                  // a direct property beats a wrapped one
    [InlineData(typeof(Created), "slug", null)]
    [InlineData(typeof(Bulk), "id", null)]                                         // collections are never searched
    public void PathTo_SearchesWrappedObjectsBreadthFirst_AndNeedsExactlyOneMatch(Type dataType, string parameter, string expectedPath)
    {
        CreatedRule.PathTo(dataType, parameter)?.Select(p => p.Name).Aggregate((a, b) => $"{a}.{b}").ShouldBe(expectedPath);

        (CreatedRule.PathTo(dataType, parameter) == null).ShouldBe(expectedPath == null);
    }

    [Fact]
    public void Location_ReadsATwoDeepId()
    {
        CreatedRule.Location(ProjectTemplate, new TwoDeep { LifecyclePhase = new Wrapped2 { Lifecycle = new Created { Id = 9 } } }).ShouldBe("/api/v2/projects/9");
    }

    [Theory]
    [InlineData(true, typeof(DeploymentEntityNotFoundException), HttpStatusCode.NotFound)]
    [InlineData(true, typeof(PackageStoreNameConflictException), HttpStatusCode.Conflict)]
    [InlineData(true, typeof(UnmappedConflict), HttpStatusCode.Conflict)]                                // marked, in no mapping table entry
    [InlineData(false, typeof(UnmappedConflict), HttpStatusCode.InternalServerError)]
    [InlineData(true, typeof(InvalidOperationException), HttpStatusCode.InternalServerError)]
    [InlineData(false, typeof(DeploymentEntityNotFoundException), HttpStatusCode.InternalServerError)]   // legacy: the table's mapping (none → 500)
    [InlineData(false, typeof(PackageStoreNameConflictException), HttpStatusCode.Conflict)]              // legacy: the table's mapping (409)
    [InlineData(false, typeof(EnvironmentNotFoundException), HttpStatusCode.InternalServerError)]
    [InlineData(true, typeof(CrossSpaceAccessDeniedException), HttpStatusCode.Forbidden)]
    [InlineData(false, typeof(CrossSpaceAccessDeniedException), HttpStatusCode.InternalServerError)]     // legacy: as it always answered
    public void GlobalExceptionFilter_AppliesTheMarkerRules_OnlyOnCanonicalRoutes(bool canonical, Type exceptionType, HttpStatusCode expected)
    {
        var httpContext = new DefaultHttpContext();

        httpContext.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(canonical ? [new CanonicalRouteMetadata("X_Y")] : []), "test"));

        var context = new ExceptionContext(new ActionContext(httpContext, new RouteData(), new ActionDescriptor()), []) { Exception = ExceptionOf(exceptionType) };

        new Squid.Api.Filters.GlobalExceptionFilter().OnException(context);

        ((SquidResponse)((ObjectResult)context.Result).Value).Code.ShouldBe(expected);
    }

    public sealed class UnmappedConflict() : InvalidOperationException("taken"), Squid.Core.Services.Common.Exceptions.IResourceConflictException;

    public sealed class Wrapped2
    {
        public Created Lifecycle { get; set; }
    }

    public sealed class TwoDeep
    {
        public Wrapped2 LifecyclePhase { get; set; }
    }

    public sealed class ThreeDeep
    {
        public TwoDeep Outer { get; set; }
    }

    public sealed class FourDeep
    {
        public ThreeDeep Outer { get; set; }
    }

    public sealed class Ambiguous
    {
        public Created First { get; set; }

        public Created Second { get; set; }
    }

    public sealed class ShallowWins
    {
        public int Id { get; set; }

        public Created Inner { get; set; }
    }

    private static SquidResponse Envelope(Outcome outcome) => outcome switch
    {
        Outcome.Success => new SquidResponse<Created> { Code = HttpStatusCode.OK, Data = new Created { Id = 42 } },
        Outcome.SuccessWithoutCode => new SquidResponse<Created> { Data = new Created { Id = 42 } },
        Outcome.FailedIds => new SquidResponse<Bulk> { Code = HttpStatusCode.OK, Data = new Bulk { FailIds = [7] } },
        Outcome.NoFailedIds => new SquidResponse<Bulk> { Code = HttpStatusCode.OK, Data = new Bulk { FailIds = [] } },
        Outcome.NullData => new SquidResponse<Created> { Code = HttpStatusCode.OK, Data = null },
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
            Route.CanonicalNotFoundWhenNull => [new CanonicalRouteMetadata("Projects_Get", NotFoundWhenNull: true)],
            _ => [new CanonicalRouteMetadata("Projects_Create", ProjectTemplate)]
        };

        httpContext.Request.PathBase = "/base";
        httpContext.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(metadata), "test"));

        var action = new ActionContext(httpContext, new RouteData(), new ActionDescriptor());

        return new ResultExecutingContext(action, [], new OkObjectResult(envelope) { StatusCode = null }, controller: null);
    }
}
