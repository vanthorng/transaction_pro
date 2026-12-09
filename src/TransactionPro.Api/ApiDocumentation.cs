using Microsoft.OpenApi;

public static class ApiDocumentation
{
    public static IServiceCollection AddTransactionProOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Transaction Pro QBO API";
            document.Info.Description = "Register at /api/auth/register, log in at /api/auth/login, create an organization, then send Authorization: Bearer and X-Organization-Id for company, import, export, and schedule operations. A configured X-Api-Key is a Development-only legacy option.";
            document.Components ??= new OpenApiComponents();
            document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
            document.Components.SecuritySchemes["ApiKey"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.ApiKey,
                Name = "X-Api-Key",
                In = ParameterLocation.Header,
                Description = "Development-only legacy operator key"
            };
            document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "opaque",
                Description = "Access token returned by /api/auth/login"
            };
            if (document.Components.Schemas?.TryGetValue("PreviewUploadForm", out var uploadSchema) == true &&
                uploadSchema is OpenApiSchema upload && upload.Properties is not null)
            {
                upload.Properties["file"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
            }
            foreach (var path in document.Paths)
            {
                if (!path.Key.StartsWith("/api/", StringComparison.Ordinal)) continue;
                if (path.Key.StartsWith("/api/auth/", StringComparison.Ordinal)) continue;
                if (path.Value.Operations is null) continue;
                foreach (var operation in path.Value.Operations.Values)
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
                    });
                    if (!path.Key.StartsWith("/api/organizations", StringComparison.Ordinal) &&
                        !path.Key.StartsWith("/api/invitations", StringComparison.Ordinal))
                    {
                        operation.Security.Add(new OpenApiSecurityRequirement
                        {
                            [new OpenApiSecuritySchemeReference("ApiKey", document)] = []
                        });
                        operation.Parameters ??= [];
                        operation.Parameters.Add(new OpenApiParameter
                        {
                            Name = "X-Organization-Id", In = ParameterLocation.Header, Required = false,
                            Description = "Required with bearer authentication; select an organization from /api/organizations"
                        });
                    }
                }
            }
            return Task.CompletedTask;
        }));
        return services;
    }
}
