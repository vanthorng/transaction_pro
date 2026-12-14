using TransactionPro.Domain;
namespace TransactionPro.Application;

public sealed record PreparedLine(string ItemId, string Description, decimal Quantity, decimal Rate, decimal Amount, string TaxCode, int SourceRow);
public sealed record PreparedInvoice(string RefNumber, string CustomerId, DateOnly Date, Region Region, IReadOnlyList<PreparedLine> Lines, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues, string AmountsInclTax = "");
public sealed class AmbiguousReferenceException(string kind, string name) : Exception($"Ambiguous {kind} '{name}'");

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
        var country = await gateway.GetCountryAsync(realmId, ct);
        return await CheckAsync(realmId, candidate, gateway, country, "Invoice", gateway.FindInvoiceIdAsync, ct);
    }

    internal static async Task<PreparedInvoice> CheckAsync(string realmId, InvoiceCandidate candidate, IQboGateway gateway,
        string country, string entity, Func<string, string, CancellationToken, Task<string?>> findDocument, CancellationToken ct)
    {
        var issues = candidate.Issues.ToList();
        if ((country.Equals("US", StringComparison.OrdinalIgnoreCase)) != (candidate.Region == Region.US))
            issues.Add(new("REGION_MISMATCH", "Template region does not match QBO company", candidate.SourceRows));
        string? customerId = null;
        try { customerId = await gateway.FindCustomerIdAsync(realmId, candidate.Customer, ct); }
        catch (AmbiguousReferenceException) { issues.Add(new("CUSTOMER_AMBIGUOUS", $"Customer '{candidate.Customer}' is ambiguous", candidate.SourceRows)); }
        if (customerId is null && !issues.Any(x => x.Code == "CUSTOMER_AMBIGUOUS")) issues.Add(new("CUSTOMER_NOT_FOUND", $"Customer '{candidate.Customer}' was not found", candidate.SourceRows));
        var existing = await findDocument(realmId, candidate.RefNumber, ct);
        if (existing is not null) issues.Add(new("DUPLICATE_DOC_NUMBER", $"{entity} {candidate.RefNumber} already exists", candidate.SourceRows));
        var lines = new List<PreparedLine>();
        foreach (var line in candidate.Lines)
        {
            string? itemId = null;
            try { itemId = await gateway.FindItemIdAsync(realmId, line.Item, ct); }
            catch (AmbiguousReferenceException) { issues.Add(new("ITEM_AMBIGUOUS", $"Item '{line.Item}' is ambiguous", [line.SourceRow])); }
            if (itemId is null && !issues.Any(x => x.Code == "ITEM_AMBIGUOUS" && x.Rows.Contains(line.SourceRow)))
                issues.Add(new("ITEM_NOT_FOUND", $"Item '{line.Item}' was not found", [line.SourceRow]));
            var taxCode = line.TaxCode;
            if (candidate.Region == Region.NonUS && taxCode.Length > 0)
            {
                try { taxCode = await gateway.FindTaxCodeIdAsync(realmId, taxCode, ct) ?? ""; }
                catch (AmbiguousReferenceException) { taxCode = ""; issues.Add(new("TAX_CODE_AMBIGUOUS", $"Tax code '{line.TaxCode}' is ambiguous", [line.SourceRow])); }
                if (taxCode.Length == 0 && !issues.Any(x => x.Code == "TAX_CODE_AMBIGUOUS" && x.Rows.Contains(line.SourceRow)))
                    issues.Add(new("TAX_CODE_NOT_FOUND", $"Tax code '{line.TaxCode}' was not found", [line.SourceRow]));
            }
            if (candidate.Region == Region.US && taxCode.Length > 0 && taxCode is not ("TAX" or "NON"))
                issues.Add(new("TAX_CODE_INVALID", "US LineTaxable must be TAX or NON", [line.SourceRow]));
            if (itemId is not null) lines.Add(new(itemId, line.Description, line.Quantity, line.Rate, line.Amount, taxCode, line.SourceRow));
        }
        return new(candidate.RefNumber, customerId ?? "", candidate.Date, candidate.Region, lines, candidate.SourceRows, issues, candidate.AmountsInclTax);
    }
}


