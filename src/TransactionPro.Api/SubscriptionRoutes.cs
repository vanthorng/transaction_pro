using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

public static class SubscriptionRoutes
{
    public static void MapSubscriptionRoutes(this WebApplication app)
    {
        var bearer = new AuthorizeAttribute { AuthenticationSchemes = IdentityConstants.BearerScheme };
        app.MapGet("/api/plans", () => Results.Ok(PlanCatalog.GetAll())).WithTags("Subscriptions")
            .WithSummary("List the free trial and upcoming paid plans");

        app.MapGet("/api/entitlements", async (RequestTenant tenant, SubscriptionStore store, CancellationToken ct) =>
            Results.Ok(await store.GetEntitlementsAsync(tenant.OrganizationId, ct)))
            .RequireAuthorization(bearer).WithTags("Subscriptions");

        var group = app.MapGroup("/api/subscriptions").RequireAuthorization(bearer).WithTags("Subscriptions");
        group.MapGet("/", async (RequestTenant tenant, SubscriptionStore store, CancellationToken ct) =>
        {
            var subscriptions = await store.ListAsync(tenant.OrganizationId, ct);
            return Results.Ok(subscriptions.Select(x => View(x)));
        }).WithSummary("List active, pending, expired, and withdrawn subscriptions");

        group.MapPost("/trial", async (RequestTenant tenant, ImportDbContext db, SubscriptionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not Guid userId || tenant.Role != "Owner") return Results.Forbid();
            var subject = await db.UserLogins.Where(x => x.UserId == userId && x.LoginProvider == "Intuit")
                .Select(x => x.ProviderKey).SingleOrDefaultAsync(ct);
            if (subject is null) return Results.Conflict(new { error = "intuit_link_required" });
            try { return Results.Ok(View(await store.StartTrialAsync(tenant.OrganizationId, userId, subject, ct))); }
            catch (SubscriptionException ex) { return Failure(ex); }
        }).WithSummary("Activate one 30-day trial for a linked Intuit owner");

        group.MapPut("/selection", async (PaidSelectionRequest request, RequestTenant tenant, SubscriptionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not Guid userId || tenant.Role != "Owner") return Results.Forbid();
            try { return Results.Ok(View(await store.SelectPaidAsync(tenant.OrganizationId, userId, request.PlanKey, request.Interval, ct))); }
            catch (SubscriptionException ex) { return Failure(ex); }
        }).WithSummary("Record a paid plan choice without activating paid access");

        group.MapDelete("/selection", async (RequestTenant tenant, SubscriptionStore store, CancellationToken ct) =>
        {
            if (tenant.UserId is not Guid userId || tenant.Role != "Owner") return Results.Forbid();
            try
            {
                await store.WithdrawPendingAsync(tenant.OrganizationId, userId, ct);
                return Results.NoContent();
            }
            catch (SubscriptionException ex) { return Failure(ex); }
        }).WithSummary("Withdraw a pending paid plan choice");
    }

    private static object View(OrganizationSubscription x) => new
    {
        x.Id, x.OrganizationId, x.PlanKey, x.Interval,
        Status = x.PlanKey == "trial" && x.EndsAt <= DateTimeOffset.UtcNow ? "TrialExpired" : x.Status,
        x.StartedAt, x.EndsAt, x.CreatedAt, x.UpdatedAt
    };

    private static IResult Failure(SubscriptionException ex) => ex.Code switch
    {
        "forbidden" => Results.Forbid(),
        "invalid_plan" => Results.BadRequest(new { error = ex.Code }),
        _ => Results.Conflict(new { error = ex.Code })
    };

    public sealed record PaidSelectionRequest(string PlanKey, string Interval);
}
