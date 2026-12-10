using Microsoft.OpenApi;

public static class ApiDocumentation
{
    public static IServiceCollection AddTransactionProOpenApi(this IServiceCollection services)
    {
        services.AddOpenApi(options => options.AddDocumentTransformer((document, _, _) =>
        {
            document.Info.Title = "Transaction Pro QBO API";
            document.Info.Description = "Start Intuit sign-in in a browser at /api/auth/intuit/start and redeem the client redirect code at /api/auth/intuit/exchange. Create an organization and start its free trial using POST /api/subscriptions/trial. Send Authorization: Bearer and X-Organization-Id for organization work.";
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
                Description = "Access token returned by /api/auth/login or /api/auth/intuit/exchange"
            };
            if (document.Components.Schemas?.TryGetValue("PreviewUploadForm", out var uploadSchema) == true &&
                uploadSchema is OpenApiSchema upload && upload.Properties is not null)
            {
                upload.Properties["file"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
            }
            foreach (var path in document.Paths)
            {
                if (!path.Key.StartsWith("/api/", StringComparison.Ordinal)) continue;
                var linking = path.Key == "/api/auth/intuit/link";
                if (path.Key == "/api/plans" || path.Key.StartsWith("/api/auth/", StringComparison.Ordinal) && !linking) continue;
                if (path.Value.Operations is null) continue;
                foreach (var operation in path.Value.Operations.Values)
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
                    });
                    if (!linking && !path.Key.StartsWith("/api/organizations", StringComparison.Ordinal) &&
                        !path.Key.StartsWith("/api/invitations", StringComparison.Ordinal))
                    {
                        if (!path.Key.StartsWith("/api/subscriptions", StringComparison.Ordinal) && path.Key != "/api/entitlements")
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
