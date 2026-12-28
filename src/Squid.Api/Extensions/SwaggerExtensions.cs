using Squid.Api.AiAgents;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Swagger;

namespace Squid.Api.Extensions;

public static class SwaggerExtensions
{
    public static IApplicationBuilder UseCustomSwagger(this IApplicationBuilder app, IConfiguration configuration)
    {
        var swagger = new SwaggerSetting(configuration);

        if (!swagger.Enabled) return app;

        app.UseSwagger(c => c.PreSerializeFilters.Add((document, _) => DevelopmentSwaggerUi.KeepBearerPrompt(document)));
        app.UseSwaggerUI(c => { c.SwaggerEndpoint("/swagger/v1/swagger.json", "Squid.Api.xml"); });

        return app;
    }

    public static void AddCustomSwagger(this IServiceCollection services)
    {
        services.AddSingleton<OpenApiDocumentCache>();
        services.AddSingleton(_ => MediatorMessageCatalog.FromHandlers(typeof(SquidModule).Assembly));
        services.AddSingleton<OperationMessages>();
        services.AddSingleton<CanonicalOperations>();
        services.AddScoped<IOperationBinder, OperationBinder>();
        services.AddSingleton<IPlannableOperations, PlannableOperations>();
        services.AddSingleton<IOperationCatalog, OperationCatalog>();
        services.AddSwaggerGen(c =>
        {
            foreach (var name in OpenApiDocuments.Names) c.SwaggerDoc(name, OpenApiDocuments.Info(name));

            c.DocInclusionPredicate(OpenApiDocuments.Includes);
            c.CustomSchemaIds(OpenApiSchemaIds.For);
            c.EnableAnnotations();
            c.AddSecurityDefinition(OpenApiSecuritySchemes.BearerAuth, OpenApiSecuritySchemes.Bearer());
            c.AddSecurityDefinition(OpenApiSecuritySchemes.ApiKeyAuth, OpenApiSecuritySchemes.ApiKey());
            c.OperationFilter<OperationIdFilter>();
            c.OperationFilter<RouteRoleFilter>();
            c.OperationFilter<SecurityRequirementFilter>();
            c.OperationFilter<EmptyMessageParameterFilter>();
            c.OperationFilter<MessageFilter>();
            c.OperationFilter<PermissionsFilter>();
            c.OperationFilter<SpaceScopeFilter>();
            c.OperationFilter<IdempotencyKeyFilter>();
            c.OperationFilter<PagingOperationFilter>();
            c.OperationFilter<ErrorResponsesFilter>();
            c.OperationFilter<AiAgentFilter>();
            c.OperationFilter<CreatedResponseFilter>();
            c.SchemaFilter<PagingSchemaFilter>();
            c.SchemaFilter<EnumNamesSchemaFilter>();
            c.SchemaFilter<SecretFieldSchemaFilter>();
        });
    }
}
