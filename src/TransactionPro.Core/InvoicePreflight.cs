namespace TransactionPro.Core;

public sealed record PreparedLine(string ItemId, string Description, decimal Quantity, decimal Rate, decimal Amount, string TaxCode, int SourceRow);
public sealed record PreparedInvoice(string RefNumber, string CustomerId, DateOnly Date, Region Region, IReadOnlyList<PreparedLine> Lines, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues, string AmountsInclTax = "");

public interface IQboGateway
{
    Task<string> GetCountryAsync(string realmId, CancellationToken ct = default);
    Task<string?> FindCustomerIdAsync(string realmId, string name, CancellationToken ct = default);
    Task<string?> FindItemIdAsync(string realmId, string name, CancellationToken ct = default);
    Task<string?> FindTaxCodeIdAsync(string realmId, string name, CancellationToken ct = default);
    Task<string?> FindInvoiceIdAsync(string realmId, string refNumber, CancellationToken ct = default);
    Task<string> CreateInvoiceAsync(string realmId, PreparedInvoice invoice, CancellationToken ct = default);
}

public static class InvoicePreflight
{
    public static async Task<PreparedInvoice> CheckAsync(string realmId, InvoiceCandidate candidate, IQboGateway gateway, CancellationToken ct = default)
    {
        var issues = candidate.Issues.ToList();
        var country = await gateway.GetCountryAsync(realmId, ct);
        if ((country.Equals("US", StringComparison.OrdinalIgnoreCase)) != (candidate.Region == Region.US))
            issues.Add(new("REGION_MISMATCH", "Template region does not match QBO company", candidate.SourceRows));
        var customerId = await gateway.FindCustomerIdAsync(realmId, candidate.Customer, ct);
        if (customerId is null) issues.Add(new("CUSTOMER_NOT_FOUND", $"Customer '{candidate.Customer}' was not found", candidate.SourceRows));
        var existing = await gateway.FindInvoiceIdAsync(realmId, candidate.RefNumber, ct);
        if (existing is not null) issues.Add(new("DUPLICATE_DOC_NUMBER", $"Invoice {candidate.RefNumber} already exists", candidate.SourceRows));
        var lines = new List<PreparedLine>();
        foreach (var line in candidate.Lines)
        {
            var itemId = await gateway.FindItemIdAsync(realmId, line.Item, ct);
            if (itemId is null) issues.Add(new("ITEM_NOT_FOUND", $"Item '{line.Item}' was not found", [line.SourceRow]));
            var taxCode = line.TaxCode;
            if (candidate.Region == Region.NonUS && taxCode.Length > 0)
            {
                taxCode = await gateway.FindTaxCodeIdAsync(realmId, taxCode, ct) ?? "";
                if (taxCode.Length == 0) issues.Add(new("TAX_CODE_NOT_FOUND", $"Tax code '{line.TaxCode}' was not found", [line.SourceRow]));
            }
            if (candidate.Region == Region.US && taxCode.Length > 0 && taxCode is not ("TAX" or "NON"))
                issues.Add(new("TAX_CODE_INVALID", "US LineTaxable must be TAX or NON", [line.SourceRow]));
            if (itemId is not null) lines.Add(new(itemId, line.Description, line.Quantity, line.Rate, line.Amount, taxCode, line.SourceRow));
        }
        return new(candidate.RefNumber, customerId ?? "", candidate.Date, candidate.Region, lines, candidate.SourceRows, issues, candidate.AmountsInclTax);
    }
}
