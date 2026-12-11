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
        var mapping = db.Model.FindEntityType(typeof(MappingPreset));
        Assert.Contains(mapping!.GetIndexes(), index => index.IsUnique &&
            index.Properties.Select(p => p.Name).SequenceEqual(new[]
            { nameof(MappingPreset.OrganizationId), nameof(MappingPreset.RealmId), nameof(MappingPreset.Region), nameof(MappingPreset.Name), nameof(MappingPreset.Entity) }));
    }
}
