using Correlate.AspNetCore;
using Correlate.DependencyInjection;
using Squid.Api.AiAgents;
using Squid.Api.Assistant;
using Squid.Api.Assistant.Runners;
using Squid.Api.Assistant.Runs;
using Squid.Api.Filters;
using Squid.Api.LiveEvents;
using Squid.Api.Mcp;
using Squid.Api.PackageUploads;
using Squid.Api.Controllers;
using Squid.Api.OpenApi;
using Squid.Api.Routing;
using Squid.Core.Constants;
using Squid.Core.Services.OctopusImport.Octopus;

namespace Squid.Api;

public class Startup
{
    private IConfiguration Configuration { get; }

    public Startup(IConfiguration configuration)
    {
        Configuration = configuration;
    }

    public void ConfigureServices(IServiceCollection services)
    {
        var octopusImportLimits = new OctopusArchiveExtractionOptions(Configuration);
        octopusImportLimits.EnsureValid();

        services.AddCorrelate(options => options.RequestHeaders = SquidApiConstants.CorrelationIdHeaders);
        services.AddControllers(options =>
            options.Conventions.Add(new OctopusImportUploadLimitConvention(octopusImportLimits)));
        services.AddOptions();
        services.AddCustomSwagger();
        services.AddHttpContextAccessor();
        services.AddHttpClientInternal();
        services.AddLogging();
        services.AddCorsPolicy(Configuration);
        services.AddJsonCompression();
        services.AddCustomAuthentication(Configuration);
        services.AddSquidHangfire(Configuration);
        services.AddSquidMcp();
        services.AddSquidLiveStreams();
        services.AddSquidAssistantToolExecutor();
        services.AddSquidAssistantRuns();
        services.AddScoped<IAssistantRunnerProtocol, AssistantRunnerProtocolService>();
        services.AddSquidAssistantContextProbe();
        services.AddSingleton<AgentAnswerMaskingFilter>();
        services.AddMvc(options =>
        {
            options.Filters.Add<GlobalExceptionFilter>();
            options.AddCanonicalRoutes();
            options.Filters.AddService<AgentAnswerMaskingFilter>();
        });
    }

    public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
    {
        // if (env.IsDevelopment())
        // {
        //     app.UseSwagger(c => c.PreSerializeFilters.Add((document, _) => DevelopmentSwaggerUi.KeepBearerPrompt(document)));
        //     app.UseSwaggerUI(c => { c.SwaggerEndpoint("/swagger/v1/swagger.json", "Squid.Api.xml"); });
        // }

        app.UseSerilogRequestLogging();
        app.UseCorrelate();
        app.UseBundledSpaFiles(env);
        app.UseResponseCompression();
        app.UseRouting();
        app.UseAiAgentEntry();
        app.UseCors();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseEndpoints(endpoints =>
        {
            endpoints.MapControllers();
            // endpoints.MapOpenApiDocuments();
            endpoints.MapSquidMcp();
            endpoints.MapSquidAssistantRunners();
            endpoints.MapSquidPackageUploads();
            endpoints.MapBundledSpaFallback(env);
        });
        app.UseSquidHangfire(Configuration);
    }
}
