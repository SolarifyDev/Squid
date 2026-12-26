using System.IO;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.OpenApi.Models;
using Squid.Api.Extensions;
using Squid.Api.OpenApi;
using Squid.Core.Settings.Swagger;
using Swashbuckle.AspNetCore.Swagger;

namespace Squid.UnitTests.Settings;

public class SwaggerSettingTests
{
    [Fact]
    public void DefaultConstructor_IsDisabledByDefault()
    {
        var setting = new SwaggerSetting();

        setting.Enabled.ShouldBeFalse();
    }

    [Fact]
    public void Configuration_WhenSectionMissing_IsDisabledByDefault()
    {
        var configuration = new ConfigurationBuilder().Build();

        var setting = new SwaggerSetting(configuration);

        setting.Enabled.ShouldBeFalse();
    }

    [Theory]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    public void Configuration_BindsEnabledFlag(string rawValue, bool expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Swagger:Enabled"] = rawValue })
            .Build();

        var setting = new SwaggerSetting(configuration);

        setting.Enabled.ShouldBe(expected);
    }

    [Theory]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/swagger/index.html")]
    public async Task UseCustomSwagger_WhenDisabled_DoesNotServeSwaggerEndpoints(string path)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Swagger:Enabled"] = "false" })
            .Build();

        var response = await ExecutePipelineAsync(configuration, path);

        response.StatusCode.ShouldBe(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task UseCustomSwagger_WhenEnabled_ServesSwaggerJsonWithBearerPrompt()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Swagger:Enabled"] = "true" })
            .Build();

        var response = await ExecutePipelineAsync(configuration, "/swagger/v1/swagger.json");

        response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        response.Body.ShouldContain($"\"{DevelopmentSwaggerUi.BearerDefinition}\"");
    }

    [Fact]
    public async Task UseCustomSwagger_WhenEnabled_ServesSwaggerUi()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Swagger:Enabled"] = "true" })
            .Build();

        var response = await ExecutePipelineAsync(configuration, "/swagger/index.html");

        response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        response.Body.ShouldContain("swagger-ui");
    }

    private static async Task<(int StatusCode, string Body)> ExecutePipelineAsync(IConfiguration configuration, string path)
    {
        var swaggerProvider = new Mock<ISwaggerProvider>();
        swaggerProvider
            .Setup(p => p.GetSwagger(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(() => new OpenApiDocument
            {
                Info = new OpenApiInfo { Title = "Squid Api", Version = "v1" },
                Components = new OpenApiComponents(),
                Paths = new OpenApiPaths()
            });

        var hostEnv = new Mock<IWebHostEnvironment>();
        hostEnv.SetupGet(e => e.WebRootFileProvider).Returns(new NullFileProvider());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddRouting();
        services.AddSingleton(swaggerProvider.Object);
        services.AddSingleton(hostEnv.Object);

        await using var provider = services.BuildServiceProvider();

        var app = new ApplicationBuilder(provider);
        app.UseCustomSwagger(configuration);
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });

        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            Request =
            {
                Method = HttpMethods.Get,
                Scheme = "http",
                Host = new HostString("localhost"),
                Path = path
            },
            Response =
            {
                Body = new MemoryStream()
            }
        };

        await app.Build()(context);

        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync();

        return (context.Response.StatusCode, body);
    }
}
