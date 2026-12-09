using System.Globalization;

namespace TransactionPro.Domain;

public enum Region { US, NonUS }
public enum IssueSeverity { Warning, Error }
public sealed record InvoiceIssue(string Code, string Message, int[] Rows, IssueSeverity Severity = IssueSeverity.Error);
public sealed record SourceRow(int Number, IReadOnlyDictionary<string, string> Values)
{
    public string Get(string name) => Values.TryGetValue(name, out var value) ? value.Trim() : "";
}
public sealed record InvoiceLine(string Item, string Description, decimal Quantity, decimal Rate, decimal Amount, string TaxCode, int SourceRow);
public sealed record InvoiceCandidate(string RefNumber, string Customer, DateOnly Date, Region Region,
    IReadOnlyList<InvoiceLine> Lines, int[] SourceRows, IReadOnlyList<InvoiceIssue> Issues, string AmountsInclTax = "");

public static class InvoiceNormalizer
{
    public static IReadOnlyList<InvoiceCandidate> Normalize(IEnumerable<SourceRow> rows, Region region)
    {
        var result = new List<InvoiceCandidate>();
        foreach (var group in rows.GroupBy(r => r.Get("RefNumber"), StringComparer.OrdinalIgnoreCase))
        {
            var members = group.ToArray();
            var first = members[0];
            var issues = new List<InvoiceIssue>();
            var sourceRows = members.Select(r => r.Number).ToArray();
            if (string.IsNullOrWhiteSpace(group.Key)) issues.Add(new("REF_REQUIRED", "RefNumber is required", sourceRows));
            if (string.IsNullOrWhiteSpace(first.Get("Customer"))) issues.Add(new("CUSTOMER_REQUIRED", "Customer is required", sourceRows));
            if (!DateOnly.TryParse(first.Get("TxnDate"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                issues.Add(new("DATE_INVALID", "TxnDate is invalid", sourceRows));
            foreach (var field in new[] { "Customer", "TxnDate", "Currency", "AmountsInclTax" })
                if (members.Any(r => !string.Equals(r.Get(field), first.Get(field), StringComparison.OrdinalIgnoreCase)))
                    issues.Add(new("HEADER_CONFLICT", $"{field} differs within RefNumber {group.Key}", sourceRows));
            if (region == Region.US && members.Any(r => !string.IsNullOrEmpty(r.Get("AmountsInclTax"))))
                issues.Add(new("REGION_TAX_MISMATCH", "AmountsInclTax is only valid for Non-US invoices", sourceRows));
            if (region == Region.NonUS && first.Get("AmountsInclTax") is { Length: > 0 } taxMode &&
                taxMode is not ("TaxInclusive" or "TaxExcluded" or "NotApplicable"))
                issues.Add(new("TAX_MODE_INVALID", "AmountsInclTax must be TaxInclusive, TaxExcluded, or NotApplicable", sourceRows));
            var lines = new List<InvoiceLine>();
            foreach (var row in members)
            {
                if (region == Region.US && row.Get("LineTaxCode").Length > 0)
                    issues.Add(new("REGION_TAX_MISMATCH", "LineTaxCode is only valid for Non-US invoices", [row.Number]));
                if (region == Region.NonUS && row.Get("LineTaxable").Length > 0)
                    issues.Add(new("REGION_TAX_MISMATCH", "LineTaxable is only valid for US invoices", [row.Number]));
                var item = row.Get("LineItem");
                var qtyText = row.Get("LineQty");
                var rateText = row.Get("LineUnitPrice");
                if (string.IsNullOrWhiteSpace(rateText)) rateText = row.Get("LineRate");
                var amountText = row.Get("LineAmount");
                var qtyValid = decimal.TryParse(qtyText, NumberStyles.Number, CultureInfo.InvariantCulture, out var qty);
                var rateValid = decimal.TryParse(rateText, NumberStyles.Number, CultureInfo.InvariantCulture, out var rate);
                var amountValid = decimal.TryParse(amountText, NumberStyles.Number, CultureInfo.InvariantCulture, out var suppliedAmount);
                if ((qtyText.Length > 0 && !qtyValid) || (rateText.Length > 0 && !rateValid) || (amountText.Length > 0 && !amountValid))
                    issues.Add(new("LINE_NUMBER_INVALID", "Quantity, unit price, or line amount is not a valid number", [row.Number]));
                if ((qtyText.Length > 0) != (rateText.Length > 0))
                    issues.Add(new("LINE_PAIR_REQUIRED", "Quantity and unit price must both be supplied, or use amount only", [row.Number]));
                var amount = amountValid ? suppliedAmount : qty * rate;
                if (amountText.Length > 0 && qtyText.Length > 0 && rateText.Length > 0 &&
                    Math.Round(qty * rate, 2, MidpointRounding.AwayFromZero) != amount)
                    issues.Add(new("LINE_AMOUNT_MISMATCH", "LineAmount does not match quantity multiplied by unit price", [row.Number]));
                if (string.IsNullOrWhiteSpace(item) || (string.IsNullOrWhiteSpace(amountText) && (qty <= 0 || rate < 0)) || amount < 0)
                    issues.Add(new("LINE_INVALID", "Invoice line needs an item and a valid nonnegative amount or quantity and rate", [row.Number]));
                else lines.Add(new(item, row.Get("LineDesc"), qty, rate, amount,
                    region == Region.US ? row.Get("LineTaxable") : row.Get("LineTaxCode"), row.Number));
            }
            result.Add(new(group.Key, first.Get("Customer"), date, region, lines, sourceRows, issues, first.Get("AmountsInclTax")));
        }
        return result;
    }
}

