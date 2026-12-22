using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using System.Threading.RateLimiting;
using Npgsql;
using Scalar.AspNetCore;
using TransactionPro.Application;
using TransactionPro.Domain;
using TransactionPro.Infrastructure;

var builder = WebApplication.CreateBuilder(args);
var connectionString = builder.Configuration.GetConnectionString("Postgres") ?? throw new InvalidOperationException("ConnectionStrings:Postgres is required");
if (builder.Configuration["ConnectionStrings:PostgresPassword"] is { } postgresPassword)
{
    var connection = new NpgsqlConnectionStringBuilder(connectionString) { Password = postgresPassword };
    connectionString = connection.ConnectionString;
}
var qboOptions = builder.Configuration.GetSection("Qbo").Get<QboOptions>() ?? new QboOptions();
var tokenCipher = new TokenCipher(qboOptions);
var intuitSignInOptions = builder.Configuration.GetSection("IntuitSignIn").Get<IntuitSignInOptions>() ?? new IntuitSignInOptions();
builder.Services.AddTransactionProOpenApi();
builder.Services.AddDbContext<ImportDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(rate =>
{
    rate.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    rate.AddPolicy("IntuitSignIn", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "local", _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = 60, Window = TimeSpan.FromMinutes(1)
        }));
});
builder.Services.AddScoped<RequestTenant>();
builder.Services.AddScoped<SubscriptionStore>();
builder.Services.AddAuthentication(IntuitSignInRoutes.SessionScheme).AddBearerToken(IntuitSignInRoutes.SessionScheme);
builder.Services.AddIdentityCore<AppUser>().AddSignInManager()
    .AddEntityFrameworkStores<ImportDbContext>();
builder.Services.AddSingleton(qboOptions);
builder.Services.AddSingleton(tokenCipher);
builder.Services.AddSingleton(intuitSignInOptions);
builder.Services.AddSingleton(sp => new IntuitDiscovery(intuitSignInOptions,
    sp.GetRequiredService<IHttpClientFactory>().CreateClient("IntuitSignIn")));
builder.Services.AddHttpClient("IntuitSignIn", client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped(sp => new IntuitSignInService(sp.GetRequiredService<ImportDbContext>(),
    intuitSignInOptions, sp.GetRequiredService<IHttpClientFactory>().CreateClient("IntuitSignIn"),
    sp.GetRequiredService<UserManager<AppUser>>(), sp.GetRequiredService<IntuitDiscovery>()));
builder.Services.AddCors(cors => cors.AddPolicy("IntuitClient", policy =>
{
    if (intuitSignInOptions.IsConfigured)
        policy.WithOrigins(new Uri(intuitSignInOptions.ClientSubscriptionUrl).GetLeftPart(UriPartial.Authority))
            .WithMethods("POST").WithHeaders("Content-Type", "Authorization").AllowCredentials();
}));
builder.Services.AddHttpClient<OAuthService>(client => client.Timeout = TimeSpan.FromSeconds(15))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<IConnectionService>(sp => sp.GetRequiredService<OAuthService>());
builder.Services.AddScoped<IQboGateway, IntuitQboGateway>();
builder.Services.AddScoped<IBillGateway, IntuitQboGateway>();
builder.Services.AddScoped<IPurchaseOrderGateway, IntuitQboGateway>();
builder.Services.AddScoped<IVendorCreditGateway, IntuitQboGateway>();
builder.Services.AddScoped<IPaymentImportGateway, IntuitQboGateway>();
builder.Services.AddScoped<ILedgerImportGateway, IntuitQboGateway>();
builder.Services.AddScoped<ITimeActivityGateway, IntuitQboGateway>();
builder.Services.AddScoped<IClassificationImportGateway, IntuitQboGateway>();
builder.Services.AddScoped<ISalesDocumentGateway, IntuitQboGateway>();
builder.Services.AddScoped<IContactGateway, IntuitQboGateway>();
builder.Services.AddScoped<ICatalogGateway, IntuitQboGateway>();
builder.Services.AddScoped<IBulkDeleteGateway, IntuitQboGateway>();
builder.Services.AddScoped<IBulkDeactivationGateway, IntuitQboGateway>();
builder.Services.AddScoped<IBulkReactivationGateway, IntuitQboGateway>();
builder.Services.AddScoped<IBulkUpdateGateway, IntuitQboGateway>();
builder.Services.AddScoped<BulkActionStore>();
builder.Services.AddScoped<IExportGateway, IntuitExportGateway>();
builder.Services.AddScoped<IExportStore, EfExportStore>();
builder.Services.AddScoped<ExportWorkflow>();
builder.Services.AddScoped<ITabularReader, TabularReader>();
builder.Services.AddScoped<IImportStore, EfImportStore>();
builder.Services.AddScoped<IBillPreviewStore, EfImportStore>();
builder.Services.AddScoped<IPurchaseOrderPreviewStore, EfImportStore>();
builder.Services.AddScoped<IVendorCreditPreviewStore, EfImportStore>();
builder.Services.AddScoped<IPaymentPreviewStore, EfImportStore>();
builder.Services.AddScoped<ILedgerPreviewStore, EfImportStore>();
builder.Services.AddScoped<ITimeActivityPreviewStore, EfImportStore>();
builder.Services.AddScoped<IClassificationPreviewStore, EfImportStore>();
builder.Services.AddScoped<ISalesDocumentPreviewStore, EfImportStore>();
builder.Services.AddScoped<IContactPreviewStore, EfImportStore>();
builder.Services.AddScoped<ICatalogPreviewStore, EfImportStore>();
builder.Services.AddScoped<PreviewCatalog>();
builder.Services.AddScoped<PreviewContacts>();
builder.Services.AddScoped<PreviewBills>();
builder.Services.AddScoped<PreviewPaymentImports>();
builder.Services.AddScoped<PreviewLedgerImports>();
builder.Services.AddScoped<PreviewTimeActivities>();
builder.Services.AddScoped<PreviewClassifications>();
builder.Services.AddScoped<PreviewSalesDocuments>();
builder.Services.AddScoped<PreviewInvoices>();
builder.Services.AddScoped<ImportWorkflow>();
builder.Services.AddScoped<ImportScheduleRunner>();
builder.Services.AddHostedService<InvoiceImportWorker>();
builder.Services.AddHostedService<ExportScheduleWorker>();
builder.Services.AddHostedService<ImportScheduleWorker>();
builder.Services.AddHostedService<BulkActionWorker>();
var app = builder.Build();
using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<ImportDbContext>().Database.MigrateAsync();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
    app.MapGet("/", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();
}
app.UseCors();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapIntuitSignInRoutes();
app.MapSubscriptionRoutes();
app.MapSampleRoutes();
app.MapOrganizationRoutes();
app.MapCompanyRoutes();
app.MapExportRoutes();
app.MapExportScheduleRoutes();
app.MapImportScheduleRoutes();
app.MapBulkDeleteRoutes();
app.MapScheduledDeleteRoutes();
app.MapBulkDeactivationRoutes();
app.MapScheduledDeactivationRoutes();
app.MapBulkReactivationRoutes();
app.MapBulkUpdateRoutes();
app.MapScheduledUpdateRoutes();
app.MapScheduledReactivationRoutes();
app.MapTransactionProRoutes();
app.Run();

public partial class Program { }

