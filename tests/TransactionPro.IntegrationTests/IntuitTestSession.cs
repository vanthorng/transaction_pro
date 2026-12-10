using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TransactionPro.Infrastructure;

namespace TransactionPro.IntegrationTests;

internal static class IntuitTestSession
{
    public static async Task<AuthenticationHeaderValue> AuthorizeAsync(WebApplicationFactory<Program> factory, HttpClient client, string email)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        var user = await db.Users.SingleOrDefaultAsync(x => x.Email == email);
        if (user is null)
        {
            user = new AppUser { Id = Guid.NewGuid(), Email = email, EmailConfirmed = true, UserName = email };
            var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
            Assert.True((await users.CreateAsync(user)).Succeeded);
            Assert.True((await users.AddLoginAsync(user, new UserLoginInfo("Intuit", user.Id.ToString(), "Intuit"))).Succeeded);
        }
        var code = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        db.IntuitHandoffs.Add(new IntuitHandoff { UserId = user.Id, ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2),
            CodeHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code))) });
        await db.SaveChangesAsync();
        using var response = await client.PostAsJsonAsync("/api/auth/intuit/exchange", new { code });
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var header = new AuthenticationHeaderValue("Bearer", json.RootElement.GetProperty("accessToken").GetString());
        client.DefaultRequestHeaders.Authorization = header;
        return header;
    }

    public static async Task UseImportOrganizationAsync(WebApplicationFactory<Program> factory, HttpClient client)
    {
        await AuthorizeAsync(factory, client, "import-tester@example.test");
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ImportDbContext>();
        var user = await db.Users.SingleAsync(x => x.Email == "import-tester@example.test");
        db.Memberships.Add(new Membership { OrganizationId = TenantIds.Legacy, UserId = user.Id, Role = "Owner" });
        await db.RealmConnections.ExecuteUpdateAsync(x => x.SetProperty(y => y.OperatorId, TenantIds.Legacy.ToString()));
        await db.OrganizationSubscriptions.Where(x => x.OrganizationId == TenantIds.Legacy && x.PlanKey == "trial")
            .ExecuteUpdateAsync(x => x.SetProperty(y => y.StartedAt, DateTimeOffset.UtcNow.AddDays(-1))
                .SetProperty(y => y.EndsAt, DateTimeOffset.UtcNow.AddDays(29)));
        await db.SaveChangesAsync();
        client.DefaultRequestHeaders.Add("X-Organization-Id", TenantIds.Legacy.ToString());
    }
}
