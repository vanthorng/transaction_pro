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
            document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
            {
                Type = SecuritySchemeType.Http,
                Scheme = "bearer",
                BearerFormat = "opaque",
                Description = "Access token returned by /api/auth/intuit/exchange or /api/auth/intuit/refresh"
            };
            foreach (var form in new[] { "PreviewUploadForm", "BillUploadForm", "ContactUploadForm", "PaymentUploadForm" })
            {
                if (document.Components.Schemas?.TryGetValue(form, out var uploadSchema) == true &&
                    uploadSchema is OpenApiSchema upload && upload.Properties is not null)
                    upload.Properties["file"] = new OpenApiSchema { Type = JsonSchemaType.String, Format = "binary" };
            }
            foreach (var path in document.Paths)
            {
                if (!path.Key.StartsWith("/api/", StringComparison.Ordinal)) continue;
                if (path.Key == "/api/plans" || path.Key.StartsWith("/api/auth/", StringComparison.Ordinal)) continue;
                if (path.Value.Operations is null) continue;
                foreach (var operation in path.Value.Operations.Values)
                {
                    operation.Security ??= [];
                    operation.Security.Add(new OpenApiSecurityRequirement
                    {
                        [new OpenApiSecuritySchemeReference("Bearer", document)] = []
                    });
                    if (!path.Key.StartsWith("/api/organizations", StringComparison.Ordinal) &&
                        !path.Key.StartsWith("/api/invitations", StringComparison.Ordinal) &&
                        !new PathString(path.Key).StartsWithSegments(SampleRoutes.Prefix))
                    {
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
