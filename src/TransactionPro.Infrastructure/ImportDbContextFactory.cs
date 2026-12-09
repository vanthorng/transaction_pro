using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace TransactionPro.Infrastructure;

public sealed class ImportDbContextFactory : IDesignTimeDbContextFactory<ImportDbContext>
{
    public ImportDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("TRANSACTION_PRO_POSTGRES")
            ?? "Host=localhost;Database=transaction_pro;Username=postgres;Password=postgres";
        return new ImportDbContext(new DbContextOptionsBuilder<ImportDbContext>().UseNpgsql(connectionString).Options);
    }
}
