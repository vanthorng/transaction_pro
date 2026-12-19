using System.Text.Json.Serialization;
using TransactionPro.Domain;

namespace TransactionPro.Application;

[JsonConverter(typeof(JsonStringEnumConverter<DepositSourceType>))]
public enum DepositSourceType { Payment, SalesReceipt }

public sealed record DepositSourceLink(DepositSourceType Type, string Id);

public sealed record DepositSourceState(DateOnly? Date, decimal? Amount, bool InUndepositedFunds,
    bool AlreadyDeposited, bool IsProtected);

public static class LinkedDeposits
{
    public static (IReadOnlySet<string> Supported, string[] Required) MappingSchema()
    {
        string[] required = ["RefNumber", "TxnDate", "DepositToAccountId", "LinkedTxnType", "LinkedTxnId", "Amount"];
        return (new HashSet<string>(required.Append("PrivateNote"), StringComparer.OrdinalIgnoreCase), required);
    }

    internal static DepositSourceLink? ParseLink(SourceRow row)
    {
        var type = row.Get("LinkedTxnType").ToUpperInvariant() switch
        {
            "PAYMENT" => (DepositSourceType?)DepositSourceType.Payment,
            "SALESRECEIPT" => DepositSourceType.SalesReceipt,
            _ => null
        };
        var id = row.Get("LinkedTxnId");
        return type is { } source && id.Length is > 0 and <= 32 && id[0] != '0' && id.All(char.IsAsciiDigit)
            ? new(source, id) : null;
    }

    internal static PreparedLedgerDocument[] MarkRepeatedSources(PreparedLedgerDocument[] documents)
    {
        var repeated = documents.SelectMany(x => x.Lines).Select(x => x.LinkedTxn).OfType<DepositSourceLink>()
            .GroupBy(x => x).Where(group => group.Skip(1).Any()).Select(group => group.Key).ToHashSet();
        if (repeated.Count == 0) return documents;

        return documents.Select(document => document with
        {
            Issues = [.. document.Issues, .. document.Lines
                .Where(line => line.LinkedTxn is { } link && repeated.Contains(link))
                .Select(line => new InvoiceIssue("DUPLICATE_LINKED_TRANSACTION",
                    "Use each Payment or Sales Receipt only once per file.", [line.SourceRow]))]
        }).ToArray();
    }

    internal static InvoiceIssue? ValidateLine(LedgerLine line, DateOnly depositDate, DepositSourceState? source)
    {
        (string Code, string Message)? problem = source switch
        {
            null => ("LINKED_TRANSACTION_NOT_FOUND", "The Payment or Sales Receipt was not found in this QuickBooks company."),
            { AlreadyDeposited: true } => ("ALREADY_DEPOSITED", "This transaction is already linked to a QuickBooks deposit."),
            { IsProtected: true } => ("LINKED_TRANSACTION_PROTECTED", "Use an active transaction that is eligible for manual settlement."),
            { InUndepositedFunds: false } => ("NOT_IN_UNDEPOSITED_FUNDS", "This transaction must be in QuickBooks Undeposited Funds."),
            { } when source.Amount != line.Amount => ("LINKED_AMOUNT_CHANGED", "Amount must equal the full transaction amount in QuickBooks."),
            { } when source.Date is not DateOnly date || date > depositDate =>
                ("LINKED_DATE_INVALID", "The deposit date must be on or after the source transaction date."),
            _ => null
        };
        return problem is { } issue ? new(issue.Code, issue.Message, [line.SourceRow]) : null;
    }
}
