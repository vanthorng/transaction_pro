using Microsoft.EntityFrameworkCore;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class TenantModelTests
{
    [Fact]
    public void OrganizationOwnsTrialAndCompanyConnection()
    {
        using var db = new ImportDbContext(new DbContextOptionsBuilder<ImportDbContext>()
            .UseNpgsql("Host=localhost;Database=unused").Options);
        var org = db.Model.FindEntityType(typeof(Organization));
        var connection = db.Model.FindEntityType(typeof(RealmConnection));
        Assert.NotNull(org);
        Assert.NotNull(org.FindProperty(nameof(Organization.TrialEndsAt)));
        Assert.NotNull(connection!.FindProperty(nameof(RealmConnection.OrganizationId)));
    }
}
