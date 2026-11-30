using System.IO;
using System.Linq;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.OpenApi.Models;
using Squid.Api.OpenApi;
using Swashbuckle.AspNetCore.Swagger;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.UnitTests.OpenApi;

public class OpenApiDocumentServingTests
{
    private static readonly OpenApiDocumentPayload Payload = OpenApiDocumentPayload.From("{\"openapi\":\"3.0.1\"}");

    [Fact]
    public void Payload_ETag_IsAQuotedHashOfTheBytes_StableForTheSameDocument()
    {
        Payload.ETag.ShouldStartWith("\"");
        Payload.ETag.ShouldEndWith("\"");
        OpenApiDocumentPayload.From("{\"openapi\":\"3.0.1\"}").ETag.ShouldBe(Payload.ETag);
        OpenApiDocumentPayload.From("{\"openapi\":\"3.0.2\"}").ETag.ShouldNotBe(Payload.ETag);
    }

    [Theory]
    [InlineData(null, StatusCodes.Status200OK)]
    [InlineData("\"other\"", StatusCodes.Status200OK)]
    [InlineData("CURRENT", StatusCodes.Status304NotModified)]
    [InlineData("W/CURRENT", StatusCodes.Status304NotModified)]
    [InlineData("\"other\", CURRENT", StatusCodes.Status304NotModified)]
    [InlineData("*", StatusCodes.Status304NotModified)]
    public async Task Write_AnswersTheDocument_OrA304WhenIfNoneMatchNamesItsTag(string ifNoneMatch, int expectedStatus)
    {
        var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };

        if (ifNoneMatch != null) context.Request.Headers.IfNoneMatch = ifNoneMatch.Replace("CURRENT", Payload.ETag);

        await OpenApiDocumentResponse.WriteAsync(context, Payload);

        context.Response.StatusCode.ShouldBe(expectedStatus);
        context.Response.Headers.ETag.ToString().ShouldBe(Payload.ETag);
        context.Response.Headers.CacheControl.ToString().ShouldBe(OpenApiDocumentResponse.CacheControl);
        context.Response.Body.Length.ShouldBe(expectedStatus == StatusCodes.Status200OK ? Payload.Json.Length : 0);
    }

    [Fact]
    public void Cache_GeneratesEachDocumentOnce()
    {
        var provider = new Mock<ISwaggerProvider>();
        provider.Setup(p => p.GetSwagger(It.IsAny<string>(), null, null)).Returns(() => new OpenApiDocument { Info = new OpenApiInfo { Title = "t", Version = "v1" }, Paths = new OpenApiPaths() });
        var cache = new OpenApiDocumentCache(provider.Object);

        var first = cache.Get(OpenApiDocuments.Full);
        var second = cache.Get(OpenApiDocuments.Full);

        second.ShouldBeSameAs(first);
        Encoding.UTF8.GetString(first.Json).ShouldNotContain("\n");
        provider.Verify(p => p.GetSwagger(OpenApiDocuments.Full, null, null), Times.Once);
    }

    [Fact]
    public void XmlComments_MissingFiles_AreSkipped_AndTheGeneratorStillConfigures()
    {
        var empty = Directory.CreateTempSubdirectory("squid-openapi-xml-").FullName;
        var options = new SwaggerGenOptions();

        try
        {
            XmlCommentFiles.Present(empty).ShouldBeEmpty();
            Should.NotThrow(() => XmlCommentFiles.IncludePresent(options, empty));
            options.OperationFilterDescriptors.ShouldBeEmpty();
        }
        finally
        {
            Directory.Delete(empty, true);
        }
    }

    [Fact]
    public void XmlComments_PresentFiles_AreIncluded()
    {
        var directory = Directory.CreateTempSubdirectory("squid-openapi-xml-").FullName;
        var options = new SwaggerGenOptions();

        try
        {
            foreach (var name in XmlCommentFiles.AssemblyNames) File.WriteAllText(Path.Combine(directory, $"{name}.xml"), "<doc><members/></doc>");

            XmlCommentFiles.Present(directory).Count.ShouldBe(XmlCommentFiles.AssemblyNames.Count);

            XmlCommentFiles.IncludePresent(options, directory);

            options.OperationFilterDescriptors.ShouldNotBeEmpty();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void XmlComments_AreShippedNextToTheApi()
    {
        XmlCommentFiles.Present(AppContext.BaseDirectory).Count.ShouldBe(XmlCommentFiles.AssemblyNames.Count, "GenerateDocumentationFile must stay on for Squid.Api and Squid.Message");
    }

    [Fact]
    public void DevelopmentSwaggerUi_KeepsTheSingleBearerPrompt_ForEveryOperation()
    {
        var operation = new OpenApiOperation { Security = OpenApiSecuritySchemes.EitherScheme() };
        var document = new OpenApiDocument { Components = new OpenApiComponents { SecuritySchemes = new Dictionary<string, OpenApiSecurityScheme> { [OpenApiSecuritySchemes.BearerAuth] = OpenApiSecuritySchemes.Bearer() } }, Paths = new OpenApiPaths { ["/api/widgets"] = new OpenApiPathItem { Operations = { [OperationType.Get] = operation } } } };

        DevelopmentSwaggerUi.KeepBearerPrompt(document);

        document.Components.SecuritySchemes.Keys.ShouldBe([DevelopmentSwaggerUi.BearerDefinition]);
        document.Components.SecuritySchemes[DevelopmentSwaggerUi.BearerDefinition].Name.ShouldBe("Authorization");
        document.SecurityRequirements.Single().Keys.Single().Reference.Id.ShouldBe(DevelopmentSwaggerUi.BearerDefinition);
        operation.Security.ShouldBeEmpty();
    }
}
