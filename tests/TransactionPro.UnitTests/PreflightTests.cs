using TransactionPro.Application;
using TransactionPro.Domain;

namespace TransactionPro.UnitTests;

public class PreflightTests
{
    [Fact]
    public async Task MissingCustomerBlocksInvoiceBeforeWrite()
    {
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([
            new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="Missing", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="1", ["LineUnitPrice"]="10" })], Region.US));
        var result = await InvoicePreflight.CheckAsync("realm", invoice, new FakeQboGateway());
        Assert.Contains(result.Issues, x => x.Code == "CUSTOMER_NOT_FOUND");
    }

    [Fact]
    public async Task NonUsUnknownTaxCodeBlocksInvoice()
    {
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([
            new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="Acme", ["TxnDate"]="2026-12-01", ["LineItem"]="Service", ["LineQty"]="1", ["LineUnitPrice"]="10", ["LineTaxCode"]="Unknown" })], Region.NonUS));
        var result = await InvoicePreflight.CheckAsync("realm", invoice, new FakeQboGateway());
        Assert.Contains(result.Issues, x => x.Code == "TAX_CODE_NOT_FOUND");
    }

    [Fact]
    public async Task AmbiguousItemBecomesCandidateIssue()
    {
        var invoice = Assert.Single(InvoiceNormalizer.Normalize([
            new SourceRow(2, new Dictionary<string,string> { ["RefNumber"]="A", ["Customer"]="Acme", ["TxnDate"]="2026-12-01", ["LineItem"]="Ambiguous", ["LineQty"]="1", ["LineUnitPrice"]="10" })], Region.US));
        var result = await InvoicePreflight.CheckAsync("realm", invoice, new FakeQboGateway());
        Assert.Contains(result.Issues, x => x.Code == "ITEM_AMBIGUOUS" && x.Rows.SequenceEqual(new[] { 2 }));
    }

    private sealed class FakeQboGateway : IQboGateway
    {
        public Task<string> GetCountryAsync(string realmId, CancellationToken ct = default) => Task.FromResult("US");
        public Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default) =>
            name == "Ambiguous" ? throw new AmbiguousReferenceException("Item", name) : Task.FromResult<string?>("1");
        public Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default) => throw new NotImplementedException();
    }
}


