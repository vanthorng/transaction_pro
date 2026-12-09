using Microsoft.OpenApi;

public static class ApiDocumentation
{
    public static IServiceCollection AddTransactionProOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Transaction Pro QBO Import API";
            document.Info.Description = "Connect a QBO sandbox company, preview an invoice file, then submit selected invoices. Use the configured Operator API key for /api routes.";
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes["ApiKey"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                Name = "X-Api-Key",
                In = ParameterLocation.Header,
                Description = "Value of Operator__ApiKey (or OPERATOR_API_KEY in Docker Compose)"
            };
            if (document.Components.Schemas?.TryGetValue("PreviewUploadForm", out var uploadSchema) == true &&
                uploadSchema is OpenApiSchema upload && upload.Properties is not null)
            {
                upload.Properties["file"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
            }
            foreach (var path in document.Paths)
            {
                if (!path.Key.StartsWith("/api/", StringComparison.Ordinal)) continue;
                if (path.Value.Operations is null) continue;
                foreach (var operation in path.Value.Operations.Values)
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference("ApiKey", document)] = []
                    });
                }
            }
            return Task.CompletedTask;
        }));
        return services;
    }
}
