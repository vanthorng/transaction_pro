using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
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
if (string.IsNullOrWhiteSpace(builder.Configuration["Operator:ApiKey"]))
    throw new InvalidOperationException("Operator:ApiKey is required");
var qboOptions = builder.Configuration.GetSection("Qbo").Get<QboOptions>() ?? new QboOptions();
var tokenCipher = new TokenCipher(qboOptions);
builder.Services.AddTransactionProOpenApi();
builder.Services.AddDbContext<ImportDbContext>(o => o.UseNpgsql(connectionString));
builder.Services.AddAuthorization();
builder.Services.AddScoped<RequestTenant>();
builder.Services.AddIdentityApiEndpoints<AppUser>()
    .AddEntityFrameworkStores<ImportDbContext>();
builder.Services.AddSingleton<IEmailSender<AppUser>, DevelopmentEmailSender>();
builder.Services.AddSingleton(qboOptions);
builder.Services.AddSingleton(tokenCipher);
builder.Services.AddHttpClient<OAuthService>();
builder.Services.AddScoped<IConnectionService>(sp => sp.GetRequiredService<OAuthService>());
builder.Services.AddScoped<IQboGateway, IntuitQboGateway>();
builder.Services.AddScoped<ITabularReader, TabularReader>();
builder.Services.AddScoped<IImportStore, EfImportStore>();
builder.Services.AddScoped<PreviewInvoices>();
builder.Services.AddScoped<ImportWorkflow>();
builder.Services.AddHostedService<InvoiceImportWorker>();
var app = builder.Build();
using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<ImportDbContext>().Database.MigrateAsync();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference();
    app.MapGet("/", () => Results.Redirect("/scalar/v1")).ExcludeFromDescription();
}
app.UseAuthentication();
app.UseAuthorization();
app.MapGroup("/api/auth").MapIdentityApi<AppUser>();
app.MapOrganizationRoutes();
app.MapCompanyRoutes();
app.MapTransactionProRoutes(builder.Configuration);
app.Run();

public partial class Program { }

